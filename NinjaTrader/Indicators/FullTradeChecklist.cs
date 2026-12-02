#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Windows.Media;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Gui.SuperDom;
using NinjaTrader.Gui.Tools;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
using NinjaTrader.Core.FloatingPoint;
using NinjaTrader.NinjaScript.DrawingTools;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
	/// <summary>
	/// Full Trade Checklist: un indicador "por compuertas" (gates). No se imprime ninguna señal
	/// hasta que sesgo, estructura y lógica de riesgo coinciden.
	///
	///   GATE 1 - CLASIFICAR : sesgo direccional con clasificador k-NN de distancia Lorentziana
	///                         (RSI, CCI, ADX, Efficiency Ratio, posición estocástica), filtrado por
	///                         chop (Efficiency Ratio) y volatilidad. Si el precio está en chop => NO BIAS.
	///   GATE 2 - CONFIRMAR  : debe existir un "draw" (Breaker Block o PD array = FVG) alineado con el
	///                         sesgo y el precio debe haber REACCIONADO en él (vela de rechazo).
	///   GATE 3 - EJECUTAR   : con sesgo + reacción se traza el plan completo: Entry, SL, TP1 y TP2
	///                         (TP en liquidez/swings aún sin barrer) con R:R. Sin plan completo => WAIT.
	///
	/// Filtros NO TRADE: noticias de alto impacto (red folder), sesión nocturna ilíquida y tarde de FOMC.
	/// Es un Indicator (no envía órdenes). Calcula al cierre de vela (OnBarClose) para no repintar.
	/// </summary>
	public class FullTradeChecklist : Indicator
	{
		#region Constantes
		private const int FeatureCount		= 5;
		private const int RsiPeriod			= 14;
		private const int CciPeriod			= 20;
		private const int AdxPeriod			= 14;
		private const int StochPeriod		= 14;
		private const int AtrPeriod			= 14;
		private const int AtrFastPeriod		= 5;
		private const int AtrSlowPeriod		= 50;
		private const double FvgMinAtr		= 0.15;	// tamaño mínimo de un FVG (en ATR) para contarlo
		private const int ObMaxWindow		= 60;	// ventana máxima (barras) entre el swing roto y la ruptura
		private const int MaxZones			= 30;
		private const int MaxSwings			= 80;
		private const int MaxOrderBlocks	= 30;
		#endregion

		#region Tipos internos
		private class Swing
		{
			public int		Bar;
			public double	Price;
			public bool		IsHigh;
			public bool		Broken;		// cerrado más allá del nivel (ruptura de estructura)
			public bool		Swept;		// mecha más allá del nivel (liquidez ya tomada)
		}

		private class Zone
		{
			public int		Id;
			public int		Dir;		// +1 soporte (busca largos), -1 resistencia (busca cortos)
			public bool		IsFvg;
			public double	Hi;
			public double	Lo;
			public int		Bar;		// barra en la que la zona pasa a estar activa
			public int		OriginBar;	// barra de origen (para dibujar)
			public bool		Drawn;

			public double Mid { get { return (Hi + Lo) / 2.0; } }
		}

		private class Plan
		{
			public int		Id;
			public int		Dir;
			public double	Entry;
			public double	Sl;
			public double	Tp1;
			public double	Tp2;
			public int		Bar;
			public bool		Tp1Hit;
			public string	ZoneName;
			public string	Outcome;
		}
		#endregion

		#region Campos
		// Sub-indicadores
		private RSI		rsi;
		private CCI		cci;
		private ADX		adx;
		private ATR		atr;
		private ATR		atrFast;
		private ATR		atrSlow;

		// Gate 1: clasificador
		private List<double[]>	features;
		private List<int>		labels;
		private double[]		knnDist;
		private int[]			knnLabel;
		private int				biasDir;
		private int				knnScore;
		private bool			isChoppy;
		private string			biasText = string.Empty;

		// Gate 2: estructura
		private List<Swing>		swings;
		private List<Zone>		obs;		// order blocks vivos (aún no invalidados)
		private List<Zone>		zones;		// zonas operables (breakers y FVG)
		private int				zoneCounter;
		private string			gate2Text = string.Empty;
		private bool			gate2Ok;

		// Gate 3: plan
		private Plan			activePlan;
		private int				planCounter;
		private int				statTp2, statTp1, statSl, statExp;
		private string			gate3Text = string.Empty;

		// No-trade
		private List<DateTime>	newsOnce;
		private List<TimeSpan>	newsDaily;
		private List<DateTime>	fomcDays;
		private string			noTradeReason = string.Empty;

		// Salidas para uso desde Strategies
		private Series<int>		biasSeries;
		private Series<int>		signalSeries;

		private Brush			chopBrush;
		#endregion

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description					= @"Checklist de 3 compuertas: sesgo (k-NN Lorentziano) + confirmación en Breaker Block/PD array + plan Entry/SL/TP1/TP2. Con filtros no-trade.";
				Name						= "FullTradeChecklist";
				Calculate					= Calculate.OnBarClose;
				IsOverlay					= true;
				DisplayInDataBox			= false;
				DrawOnPricePanel			= true;
				PaintPriceMarkers			= false;
				IsSuspendedWhileInactive	= true;
				MaximumBarsLookBack			= MaximumBarsLookBack.Infinite;

				// Gate 1
				KNeighbors					= 8;
				TrainingBars				= 2000;
				LabelHorizon				= 4;
				SampleStep					= 4;
				MinConsensus				= 4;
				UseChopFilter				= true;
				ChopPeriod					= 20;
				ChopThreshold				= 0.25;
				UseVolatilityFilter			= true;
				MinVolRatio					= 0.7;
				ShowChopShading				= true;

				// Gate 2
				SwingStrength				= 5;
				UseFvg						= true;
				ZoneMaxAge					= 300;
				MaxZoneAtr					= 3.0;
				ShowZones					= true;

				// Gate 3
				SlBufferAtr					= 0.25;
				MinStopAtr					= 0.5;
				MaxRiskAtr					= 3.0;
				MinRR						= 1.0;
				Tp2FallbackR				= 2.0;
				RequireLiquidityTarget		= true;
				PlanMaxBars					= 150;
				EnableAlerts				= false;

				// No-trade (todas las horas en hora de Nueva York)
				ChartOffsetHours			= 0;
				UseNewsFilter				= true;
				NewsTimes					= string.Empty;
				NewsMinutesBefore			= 15;
				NewsMinutesAfter			= 30;
				UseOvernightFilter			= true;
				OvernightStart				= new DateTime(2000, 1, 1, 18, 0, 0);
				OvernightEnd				= new DateTime(2000, 1, 1, 8, 0, 0);
				UseFomcFilter				= true;
				FomcDates					= "2025-01-29;2025-03-19;2025-05-07;2025-06-18;2025-07-30;2025-09-17;2025-10-29;2025-12-10;"
											+ "2026-01-28;2026-03-18;2026-04-29;2026-06-17;2026-07-29;2026-09-16;2026-10-28;2026-12-09;"
											+ "2027-01-27;2027-03-17;2027-04-28;2027-06-09;2027-07-28;2027-09-15;2027-10-27;2027-11-17";
				FomcStart					= new DateTime(2000, 1, 1, 12, 0, 0);
				FomcEnd						= new DateTime(2000, 1, 1, 17, 0, 0);

				// Visual
				ShowPanel					= true;
				LongBrush					= Brushes.MediumAquamarine;
				ShortBrush					= Brushes.Salmon;
				EntryBrush					= Brushes.LightSteelBlue;
			}
			else if (State == State.DataLoaded)
			{
				rsi			= RSI(RsiPeriod, 1);
				cci			= CCI(CciPeriod);
				adx			= ADX(AdxPeriod);
				atr			= ATR(AtrPeriod);
				atrFast		= ATR(AtrFastPeriod);
				atrSlow		= ATR(AtrSlowPeriod);

				features	= new List<double[]>();
				labels		= new List<int>();
				knnDist		= new double[Math.Max(1, KNeighbors)];
				knnLabel	= new int[Math.Max(1, KNeighbors)];

				swings		= new List<Swing>();
				obs			= new List<Zone>();
				zones		= new List<Zone>();
				activePlan	= null;
				zoneCounter	= 0;
				planCounter	= 0;
				statTp2 = statTp1 = statSl = statExp = 0;

				biasSeries		= new Series<int>(this, MaximumBarsLookBack.Infinite);
				signalSeries	= new Series<int>(this, MaximumBarsLookBack.Infinite);

				SolidColorBrush shade = new SolidColorBrush(Color.FromArgb(45, 128, 128, 128));
				shade.Freeze();
				chopBrush = shade;

				ParseNoTradeLists();
			}
		}

		protected override void OnBarUpdate()
		{
			if (BarsInProgress != 0)
				return;

			int c = CurrentBar;

			// --- Historial de features y etiquetas (índice de lista == índice de barra) ---
			features.Add(null);
			labels.Add(0);
			if (c >= LabelHorizon)
				labels[c - LabelHorizon] = Math.Sign(Close[0] - Close[LabelHorizon]);

			biasSeries[0]	= 0;
			signalSeries[0]	= 0;

			if (c < Warmup)
				return;

			features[c] = BuildFeatures();
			double atrNow = atr[0];

			// --- Estructura: swings, zonas existentes ---
			UpdateSwings(c);
			UpdateZones(c);

			// --- Gate 1: clasificar ---
			EvaluateBias(c);
			biasSeries[0] = biasDir;

			// --- No-trade ---
			noTradeReason = CheckNoTrade();

			// --- Seguimiento de un plan activo ---
			UpdateActivePlan(c);

			// --- Gate 2 + Gate 3 ---
			gate2Ok		= false;
			gate2Text	= string.Empty;
			string waitReason = string.Empty;

			if (activePlan != null)
			{
				gate2Ok		= true;
				gate2Text	= "Reacción en " + activePlan.ZoneName;
			}
			else if (biasDir == 0)
			{
				gate2Text	= BuildZoneInfo();
				waitReason	= "ESPERAR (sin sesgo)";
			}
			else
			{
				Zone hit = FindReaction(biasDir);
				if (hit == null)
				{
					gate2Text	= BuildZoneInfo();
					waitReason	= "ESPERAR (sin reacción en zona)";
				}
				else if (noTradeReason.Length > 0)
				{
					gate2Ok		= true;
					gate2Text	= "Reacción en " + ZoneName(hit);
					waitReason	= "NO TRADE";
				}
				else
				{
					gate2Ok		= true;
					gate2Text	= "Reacción en " + ZoneName(hit);

					string failReason;
					Plan plan = BuildPlan(biasDir, hit, atrNow, out failReason);
					if (plan == null)
						waitReason = "ESPERAR (" + failReason + ")";
					else
						EmitPlan(plan, hit, c);
				}
			}

			// Texto de la compuerta 3 (se evalúa después de una posible emisión de plan en esta barra).
			gate3Text = activePlan != null ? PlanSummary(activePlan) : waitReason;

			// --- Nuevas estructuras (actúan desde la barra siguiente) ---
			ProcessStructureBreaks(c, atrNow);
			DetectFvg(c, atrNow);

			// --- Dibujo ---
			if (ShowChopShading && isChoppy)
				BackBrush = chopBrush;

			bool lastBars = State == State.Realtime || c >= Count - 2;
			if (lastBars)
			{
				if (ShowZones)
				{
					foreach (Zone z in zones)
						DrawZone(z, c, c);
				}
				if (activePlan != null)
					DrawPlan(activePlan, c);
				if (ShowPanel)
					UpdatePanel();
			}
		}

		#region Gate 1: sesgo
		private int Warmup
		{
			get { return Math.Max(60, ChopPeriod + 5); }
		}

		private double[] BuildFeatures()
		{
			double[] f = new double[FeatureCount];
			f[0] = rsi[0];
			f[1] = Math.Max(0, Math.Min(100, (cci[0] + 200.0) / 4.0));
			f[2] = adx[0];
			f[3] = 100.0 * EfficiencyRatio(ChopPeriod);
			f[4] = StochPosition(StochPeriod);
			return f;
		}

		// Efficiency Ratio de Kaufman: 1 = tendencia limpia, 0 = chop puro.
		private double EfficiencyRatio(int period)
		{
			if (CurrentBar < period)
				return 0;

			double path = 0;
			for (int i = 0; i < period; i++)
				path += Math.Abs(Close[i] - Close[i + 1]);

			if (path <= 0)
				return 0;

			return Math.Abs(Close[0] - Close[period]) / path;
		}

		private double StochPosition(int period)
		{
			double hh = double.MinValue;
			double ll = double.MaxValue;
			for (int i = 0; i < period; i++)
			{
				hh = Math.Max(hh, High[i]);
				ll = Math.Min(ll, Low[i]);
			}
			double range = hh - ll;
			return range > 0 ? 100.0 * (Close[0] - ll) / range : 50.0;
		}

		private void EvaluateBias(int c)
		{
			biasDir		= 0;
			knnScore	= 0;
			isChoppy	= false;

			double er = EfficiencyRatio(ChopPeriod);
			if (UseChopFilter && er < ChopThreshold)
			{
				isChoppy	= true;
				biasText	= "SIN SESGO - chop (ER " + er.ToString("0.00", CultureInfo.InvariantCulture) + ")";
				return;
			}

			if (UseVolatilityFilter && atrSlow[0] > 0 && atrFast[0] < MinVolRatio * atrSlow[0])
			{
				isChoppy	= true;
				biasText	= "SIN SESGO - volatilidad baja";
				return;
			}

			knnScore = ComputeKnnScore(c);
			int need = Math.Min(MinConsensus, Math.Max(1, KNeighbors));

			if (knnScore >= need)
			{
				biasDir		= 1;
				biasText	= "LONG (score +" + knnScore + "/" + KNeighbors + ")";
			}
			else if (knnScore <= -need)
			{
				biasDir		= -1;
				biasText	= "SHORT (score " + knnScore + "/" + KNeighbors + ")";
			}
			else
			{
				biasText	= "SIN SESGO - sin consenso (score " + knnScore + ")";
			}
		}

		// k-NN con distancia Lorentziana: d = SUM ln(1 + |x_i - y_i|).
		// Cada vecino vota con la dirección que tomó el precio LabelHorizon barras después.
		private int ComputeKnnScore(int c)
		{
			int k = Math.Max(1, KNeighbors);
			if (knnDist.Length != k)
			{
				knnDist		= new double[k];
				knnLabel	= new int[k];
			}

			double[] cur	= features[c];
			int n			= 0;
			int lastTrain	= c - LabelHorizon;			// última barra con etiqueta ya conocida
			int first		= Math.Max(Warmup, c - TrainingBars);
			int step		= Math.Max(1, SampleStep);

			for (int i = lastTrain; i >= first; i -= step)
			{
				double[] f = features[i];
				int lab = labels[i];
				if (f == null || lab == 0)
					continue;

				double d = 0;
				for (int j = 0; j < FeatureCount; j++)
					d += Math.Log(1.0 + Math.Abs(cur[j] - f[j]));

				int pos;
				if (n < k)
				{
					pos = n;
					n++;
				}
				else if (d < knnDist[k - 1])
				{
					pos = k - 1;
				}
				else
				{
					continue;
				}

				knnDist[pos]	= d;
				knnLabel[pos]	= lab;
				while (pos > 0 && knnDist[pos] < knnDist[pos - 1])
				{
					double td = knnDist[pos];	knnDist[pos]	= knnDist[pos - 1];		knnDist[pos - 1]	= td;
					int tl = knnLabel[pos];		knnLabel[pos]	= knnLabel[pos - 1];	knnLabel[pos - 1]	= tl;
					pos--;
				}
			}

			if (n < k)
				return 0;		// historial insuficiente

			int sum = 0;
			for (int i = 0; i < k; i++)
				sum += knnLabel[i];
			return sum;
		}
		#endregion

		#region Gate 2: swings, order blocks, breakers y FVG
		private void UpdateSwings(int c)
		{
			int s = SwingStrength;
			if (c >= 2 * s)
			{
				double pivotHigh	= High[s];
				double pivotLow		= Low[s];
				bool isSwingHigh	= true;
				bool isSwingLow		= true;

				for (int j = 1; j <= s; j++)
				{
					// lado derecho (más reciente): un empate invalida; lado izquierdo: solo si es mayor
					if (High[s - j] >= pivotHigh || High[s + j] > pivotHigh)
						isSwingHigh = false;
					if (Low[s - j] <= pivotLow || Low[s + j] < pivotLow)
						isSwingLow = false;
				}

				if (isSwingHigh)
					swings.Add(new Swing { Bar = c - s, Price = pivotHigh, IsHigh = true });
				if (isSwingLow)
					swings.Add(new Swing { Bar = c - s, Price = pivotLow, IsHigh = false });

				while (swings.Count > MaxSwings)
					swings.RemoveAt(0);
			}

			// Liquidez tomada: la mecha de la barra actual superó el nivel.
			foreach (Swing sw in swings)
			{
				if (sw.Swept)
					continue;
				if (sw.IsHigh && High[0] > sw.Price)
					sw.Swept = true;
				else if (!sw.IsHigh && Low[0] < sw.Price)
					sw.Swept = true;
			}
		}

		// Ruptura de estructura (cierre más allá de un swing) => se crea un Order Block.
		private void ProcessStructureBreaks(int c, double atrNow)
		{
			Swing brokenHigh	= null;
			Swing brokenLow		= null;

			foreach (Swing sw in swings)
			{
				if (sw.Broken)
					continue;

				if (sw.IsHigh && Close[0] > sw.Price)
				{
					sw.Broken = true;
					if (brokenHigh == null || sw.Bar > brokenHigh.Bar)
						brokenHigh = sw;
				}
				else if (!sw.IsHigh && Close[0] < sw.Price)
				{
					sw.Broken = true;
					if (brokenLow == null || sw.Bar > brokenLow.Bar)
						brokenLow = sw;
				}
			}

			if (brokenHigh != null)
				CreateOrderBlock(1, brokenHigh.Bar, c, atrNow);
			if (brokenLow != null)
				CreateOrderBlock(-1, brokenLow.Bar, c, atrNow);
		}

		// OB alcista: vela de mínimo más bajo entre el swing roto y la ruptura (origen del impulso).
		// OB bajista: vela de máximo más alto. Si el OB falla más adelante pasa a ser Breaker.
		private void CreateOrderBlock(int dir, int startBar, int c, double atrNow)
		{
			if (c - startBar > ObMaxWindow || startBar >= c)
				return;

			int idx = -1;
			if (dir > 0)
			{
				double ext = double.MaxValue;
				for (int i = startBar; i < c; i++)
				{
					double lo = Low.GetValueAt(i);
					if (lo < ext) { ext = lo; idx = i; }
				}
			}
			else
			{
				double ext = double.MinValue;
				for (int i = startBar; i < c; i++)
				{
					double hi = High.GetValueAt(i);
					if (hi > ext) { ext = hi; idx = i; }
				}
			}

			if (idx < 0)
				return;

			double zHi = High.GetValueAt(idx);
			double zLo = Low.GetValueAt(idx);
			double h = zHi - zLo;
			if (h <= 0 || h > MaxZoneAtr * atrNow)
				return;

			foreach (Zone ex in obs)
				if (ex.Bar == idx && ex.Dir == dir)
					return;

			obs.Add(new Zone { Dir = dir, Hi = zHi, Lo = zLo, Bar = idx, OriginBar = idx });
			while (obs.Count > MaxOrderBlocks)
				obs.RemoveAt(0);
		}

		// Fair Value Gap de 3 velas = PD array adicional.
		private void DetectFvg(int c, double atrNow)
		{
			if (!UseFvg || c < 2)
				return;

			double minGap = FvgMinAtr * atrNow;

			if (Low[0] > High[2] && (Low[0] - High[2]) >= minGap)
				AddZone(new Zone { Dir = 1, IsFvg = true, Lo = High[2], Hi = Low[0], Bar = c, OriginBar = c - 2 });
			else if (High[0] < Low[2] && (Low[2] - High[0]) >= minGap)
				AddZone(new Zone { Dir = -1, IsFvg = true, Lo = High[0], Hi = Low[2], Bar = c, OriginBar = c - 2 });
		}

		private void UpdateZones(int c)
		{
			// Order blocks: expiran o fallan (cierre al otro lado) y se convierten en Breakers.
			for (int i = obs.Count - 1; i >= 0; i--)
			{
				Zone ob = obs[i];
				if (c - ob.Bar > ZoneMaxAge)
				{
					obs.RemoveAt(i);
					continue;
				}

				int breakerDir = 0;
				if (ob.Dir > 0 && Close[0] < ob.Lo)
					breakerDir = -1;		// OB alcista fallido => Breaker bajista (resistencia)
				else if (ob.Dir < 0 && Close[0] > ob.Hi)
					breakerDir = 1;			// OB bajista fallido => Breaker alcista (soporte)

				if (breakerDir != 0)
				{
					obs.RemoveAt(i);
					AddZone(new Zone { Dir = breakerDir, IsFvg = false, Hi = ob.Hi, Lo = ob.Lo, Bar = c, OriginBar = ob.Bar });
				}
			}

			// Zonas operables: se invalidan si el precio cierra a través de ellas.
			for (int i = zones.Count - 1; i >= 0; i--)
			{
				Zone z = zones[i];
				if (z.Bar == c)
					continue;

				bool dead = c - z.Bar > ZoneMaxAge
					|| (z.Dir > 0 && Close[0] < z.Lo)
					|| (z.Dir < 0 && Close[0] > z.Hi);

				if (dead)
					RemoveZoneAt(i);
			}
		}

		private void AddZone(Zone z)
		{
			z.Id = ++zoneCounter;
			if (zones.Count >= MaxZones)
				RemoveZoneAt(0);
			zones.Add(z);
		}

		private void RemoveZoneAt(int i)
		{
			Zone z = zones[i];
			if (z.Drawn)
			{
				RemoveDrawObject(ZoneTag(z));
				RemoveDrawObject(ZoneTag(z) + "_t");
			}
			zones.RemoveAt(i);
		}

		// Reacción: la vela entra en la zona y la rechaza (cierra del lado del sesgo, pasada la mitad de la zona).
		private Zone FindReaction(int dir)
		{
			for (int i = zones.Count - 1; i >= 0; i--)
			{
				Zone z = zones[i];
				if (z.Dir != dir || z.Bar >= CurrentBar)
					continue;

				if (dir > 0)
				{
					if (Low[0] <= z.Hi && Close[0] > z.Mid && Close[0] > Open[0])
						return z;
				}
				else
				{
					if (High[0] >= z.Lo && Close[0] < z.Mid && Close[0] < Open[0])
						return z;
				}
			}
			return null;
		}

		private string BuildZoneInfo()
		{
			Zone best		= null;
			double bestDist	= double.MaxValue;

			foreach (Zone z in zones)
			{
				if (biasDir != 0 && z.Dir != biasDir)
					continue;

				double dist = 0;
				if (Close[0] > z.Hi)		dist = Close[0] - z.Hi;
				else if (Close[0] < z.Lo)	dist = z.Lo - Close[0];

				if (dist < bestDist)
				{
					bestDist	= dist;
					best		= z;
				}
			}

			if (best == null)
				return "Sin zona activa (breaker/FVG)";

			return ZoneName(best) + " " + Fmt(best.Lo) + "-" + Fmt(best.Hi) + " (esperando reacción)";
		}

		private string ZoneName(Zone z)
		{
			string kind = z.IsFvg ? "FVG" : "Breaker";
			return kind + (z.Dir > 0 ? " alcista" : " bajista");
		}
		#endregion

		#region Gate 3: plan de trade
		private Plan BuildPlan(int dir, Zone z, double atrNow, out string failReason)
		{
			failReason = string.Empty;

			if (atrNow <= 0)
			{
				failReason = "ATR no disponible";
				return null;
			}

			double entry	= Close[0];
			double buffer	= SlBufferAtr * atrNow;
			double sl;

			if (dir > 0)
			{
				sl = Math.Min(z.Lo, Low[0]) - buffer;
				sl = Math.Min(sl, entry - MinStopAtr * atrNow);
			}
			else
			{
				sl = Math.Max(z.Hi, High[0]) + buffer;
				sl = Math.Max(sl, entry + MinStopAtr * atrNow);
			}
			sl = Instrument.MasterInstrument.RoundToTickSize(sl);

			double risk = Math.Abs(entry - sl);
			if (risk <= 0)
			{
				failReason = "riesgo nulo";
				return null;
			}
			if (risk > MaxRiskAtr * atrNow)
			{
				failReason = "stop demasiado amplio";
				return null;
			}

			// Objetivos: liquidez aún sin barrer (swings) en la dirección del trade, del más cercano al más lejano.
			List<double> targets = new List<double>();
			foreach (Swing sw in swings)
			{
				if (sw.Swept)
					continue;
				if (dir > 0 && sw.IsHigh && sw.Price > entry)
					targets.Add(sw.Price);
				else if (dir < 0 && !sw.IsHigh && sw.Price < entry)
					targets.Add(sw.Price);
			}
			targets.Sort();
			if (dir < 0)
				targets.Reverse();

			double tp1 = double.NaN;
			double tp2 = double.NaN;
			foreach (double t in targets)
			{
				if (double.IsNaN(tp1))
				{
					if (Math.Abs(t - entry) >= MinRR * risk)
						tp1 = t;
				}
				else if (Math.Abs(t - tp1) >= 0.25 * risk)
				{
					tp2 = t;
					break;
				}
			}

			if (double.IsNaN(tp1))
			{
				if (RequireLiquidityTarget)
				{
					failReason = "sin PD array/liquidez por barrer";
					return null;
				}
				tp1 = entry + dir * Math.Max(MinRR, 1.0) * risk;
			}

			if (double.IsNaN(tp2))
			{
				tp2 = entry + dir * Tp2FallbackR * risk;
				if ((tp2 - tp1) * dir < 0.25 * risk)
					tp2 = tp1 + dir * risk;
			}

			Plan p = new Plan();
			p.Dir		= dir;
			p.Entry		= entry;
			p.Sl		= sl;
			p.Tp1		= Instrument.MasterInstrument.RoundToTickSize(tp1);
			p.Tp2		= Instrument.MasterInstrument.RoundToTickSize(tp2);
			p.Bar		= CurrentBar;
			p.ZoneName	= ZoneName(z);
			return p;
		}

		private void EmitPlan(Plan p, Zone z, int c)
		{
			p.Id = ++planCounter;
			activePlan = p;

			signalSeries[0] = p.Dir;

			// La zona que originó la señal queda dibujada de forma permanente.
			zones.Remove(z);
			if (ShowZones)
				DrawZone(z, c, c);

			Brush b = p.Dir > 0 ? LongBrush : ShortBrush;
			string word = p.Dir > 0 ? "LONG" : "SHORT";
			if (p.Dir > 0)
			{
				Draw.ArrowUp(this, "FTC_Sig_" + p.Id, false, 0, Low[0] - TickSize, b);
				Draw.Text(this, "FTC_SigT_" + p.Id, false, word, 0, Low[0] - TickSize, 28, b, new SimpleFont("Consolas", 10), System.Windows.TextAlignment.Center, Brushes.Transparent, Brushes.Transparent, 0);
			}
			else
			{
				Draw.ArrowDown(this, "FTC_Sig_" + p.Id, false, 0, High[0] + TickSize, b);
				Draw.Text(this, "FTC_SigT_" + p.Id, false, word, 0, High[0] + TickSize, -28, b, new SimpleFont("Consolas", 10), System.Windows.TextAlignment.Center, Brushes.Transparent, Brushes.Transparent, 0);
			}

			DrawPlan(p, c);

			if (EnableAlerts && State == State.Realtime)
				Alert("FTC_" + p.Id, Priority.High, "FullTradeChecklist: " + Instrument.FullName + " | " + PlanSummary(p), string.Empty, 10, Brushes.Transparent, b);
		}

		private void UpdateActivePlan(int c)
		{
			Plan p = activePlan;
			if (p == null || c <= p.Bar)
				return;

			bool isLong		= p.Dir > 0;
			bool slHit		= isLong ? Low[0] <= p.Sl : High[0] >= p.Sl;
			bool tp1Reached	= isLong ? High[0] >= p.Tp1 : Low[0] <= p.Tp1;
			bool tp2Reached	= isLong ? High[0] >= p.Tp2 : Low[0] <= p.Tp2;

			if (!p.Tp1Hit)
			{
				// Si SL y TP caen en la misma vela se asume SL primero (criterio conservador).
				if (slHit)			{ ResolvePlan(p, "SL", c); return; }
				if (tp1Reached)		p.Tp1Hit = true;
				if (tp2Reached)		{ ResolvePlan(p, "TP2", c); return; }
			}
			else
			{
				if (slHit)			{ ResolvePlan(p, "TP1", c); return; }
				if (tp2Reached)		{ ResolvePlan(p, "TP2", c); return; }
			}

			if (c - p.Bar >= PlanMaxBars)
				ResolvePlan(p, p.Tp1Hit ? "TP1" : "EXP", c);
		}

		private void ResolvePlan(Plan p, string outcome, int c)
		{
			p.Outcome = outcome;
			if (outcome == "TP2")		statTp2++;
			else if (outcome == "TP1")	statTp1++;
			else if (outcome == "SL")	statSl++;
			else						statExp++;

			DrawPlan(p, c);
			activePlan = null;
		}

		private string PlanSummary(Plan p)
		{
			double risk = Math.Abs(p.Entry - p.Sl);
			double r1	= Math.Abs(p.Tp1 - p.Entry) / risk;
			double r2	= Math.Abs(p.Tp2 - p.Entry) / risk;
			return (p.Dir > 0 ? "LONG" : "SHORT")
				+ "  E " + Fmt(p.Entry)
				+ "  SL " + Fmt(p.Sl)
				+ "  TP1 " + Fmt(p.Tp1) + " (" + r1.ToString("0.0", CultureInfo.InvariantCulture) + "R)"
				+ "  TP2 " + Fmt(p.Tp2) + " (" + r2.ToString("0.0", CultureInfo.InvariantCulture) + "R)";
		}
		#endregion

		#region No-trade
		private void ParseNoTradeLists()
		{
			newsOnce	= new List<DateTime>();
			newsDaily	= new List<TimeSpan>();
			fomcDays	= new List<DateTime>();

			string[] dateTimeFormats	= { "yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm", "yyyy-M-d H:mm" };
			string[] timeFormats		= { "H:mm", "HH:mm" };
			string[] dateFormats		= { "yyyy-MM-dd", "yyyy-M-d" };
			char[] separators			= { ';', '\n', '\r' };

			if (!string.IsNullOrEmpty(NewsTimes))
			{
				foreach (string raw in NewsTimes.Split(separators, StringSplitOptions.RemoveEmptyEntries))
				{
					string token = raw.Trim();
					DateTime dt;
					if (DateTime.TryParseExact(token, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
						newsOnce.Add(dt);
					else if (DateTime.TryParseExact(token, timeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
						newsDaily.Add(dt.TimeOfDay);
				}
			}

			if (!string.IsNullOrEmpty(FomcDates))
			{
				foreach (string raw in FomcDates.Split(separators, StringSplitOptions.RemoveEmptyEntries))
				{
					DateTime dt;
					if (DateTime.TryParseExact(raw.Trim(), dateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
						fomcDays.Add(dt.Date);
				}
			}
		}

		// Devuelve el motivo de no-trade para la barra actual, o cadena vacía si se puede operar.
		private string CheckNoTrade()
		{
			DateTime et = Time[0].AddHours(-ChartOffsetHours);	// hora de Nueva York
			TimeSpan tod = et.TimeOfDay;

			if (UseNewsFilter)
			{
				foreach (DateTime ev in newsOnce)
					if (InWindow(et, ev))
						return "Noticia red folder (" + ev.ToString("HH:mm", CultureInfo.InvariantCulture) + ")";

				foreach (TimeSpan ts in newsDaily)
					for (int d = -1; d <= 1; d++)
					{
						DateTime ev = et.Date.AddDays(d) + ts;
						if (InWindow(et, ev))
							return "Noticia red folder (" + ev.ToString("HH:mm", CultureInfo.InvariantCulture) + ")";
					}
			}

			if (UseFomcFilter && fomcDays.Contains(et.Date) && InTimeRange(tod, FomcStart.TimeOfDay, FomcEnd.TimeOfDay))
				return "Tarde de FOMC";

			if (UseOvernightFilter && InTimeRange(tod, OvernightStart.TimeOfDay, OvernightEnd.TimeOfDay))
				return "Sesión nocturna ilíquida";

			return string.Empty;
		}

		private bool InWindow(DateTime t, DateTime ev)
		{
			return t >= ev.AddMinutes(-NewsMinutesBefore) && t <= ev.AddMinutes(NewsMinutesAfter);
		}

		// Rango horario [start, end) que puede cruzar la medianoche.
		private static bool InTimeRange(TimeSpan t, TimeSpan start, TimeSpan end)
		{
			if (start == end)
				return false;
			if (start < end)
				return t >= start && t < end;
			return t >= start || t < end;
		}
		#endregion

		#region Dibujo
		private string ZoneTag(Zone z)
		{
			return "FTC_Zone_" + z.Id;
		}

		private void DrawZone(Zone z, int c, int endBar)
		{
			Brush b = z.Dir > 0 ? LongBrush : ShortBrush;
			string tag = ZoneTag(z);
			int startAgo = Math.Max(c - z.OriginBar, 0);
			int endAgo = Math.Max(c - endBar, 0);

			Draw.Rectangle(this, tag, false, startAgo, z.Hi, endAgo, z.Lo, b, b, 25);
			Draw.Text(this, tag + "_t", false, z.IsFvg ? "FVG" : "BREAKER BLOCK", endAgo, z.Hi, 10, b, new SimpleFont("Consolas", 9), System.Windows.TextAlignment.Right, Brushes.Transparent, Brushes.Transparent, 0);
			z.Drawn = true;
		}

		private void DrawPlan(Plan p, int endBar)
		{
			int startAgo	= CurrentBar - p.Bar;
			int endAgo		= CurrentBar - endBar;
			string id		= p.Id.ToString(CultureInfo.InvariantCulture);
			double risk		= Math.Abs(p.Entry - p.Sl);
			Brush tpBrush	= p.Dir > 0 ? LongBrush : ShortBrush;
			Brush slBrush	= p.Dir > 0 ? ShortBrush : LongBrush;
			SimpleFont font	= new SimpleFont("Consolas", 9);

			string tp1Text	= "TP1 " + Fmt(p.Tp1) + " (" + (Math.Abs(p.Tp1 - p.Entry) / risk).ToString("0.0", CultureInfo.InvariantCulture) + "R)" + (p.Tp1Hit ? " OK" : string.Empty);
			string tp2Text	= "TP2 " + Fmt(p.Tp2) + " (" + (Math.Abs(p.Tp2 - p.Entry) / risk).ToString("0.0", CultureInfo.InvariantCulture) + "R)" + (p.Outcome == "TP2" ? " OK" : string.Empty);
			string slText	= "SL " + Fmt(p.Sl) + (p.Outcome == "SL" ? " X" : string.Empty);
			string enText	= "ENTRY " + Fmt(p.Entry);

			Draw.Line(this, "FTC_TP2_" + id, false, startAgo, p.Tp2, endAgo, p.Tp2, tpBrush, DashStyleHelper.Dash, 1);
			Draw.Line(this, "FTC_TP1_" + id, false, startAgo, p.Tp1, endAgo, p.Tp1, tpBrush, DashStyleHelper.Dash, 1);
			Draw.Line(this, "FTC_EN_" + id, false, startAgo, p.Entry, endAgo, p.Entry, EntryBrush, DashStyleHelper.Solid, 1);
			Draw.Line(this, "FTC_SL_" + id, false, startAgo, p.Sl, endAgo, p.Sl, slBrush, DashStyleHelper.Dash, 1);

			Draw.Text(this, "FTC_TP2T_" + id, false, tp2Text, endAgo, p.Tp2, 0, tpBrush, font, System.Windows.TextAlignment.Left, Brushes.Transparent, Brushes.Transparent, 0);
			Draw.Text(this, "FTC_TP1T_" + id, false, tp1Text, endAgo, p.Tp1, 0, tpBrush, font, System.Windows.TextAlignment.Left, Brushes.Transparent, Brushes.Transparent, 0);
			Draw.Text(this, "FTC_ENT_" + id, false, enText, endAgo, p.Entry, 0, EntryBrush, font, System.Windows.TextAlignment.Left, Brushes.Transparent, Brushes.Transparent, 0);
			Draw.Text(this, "FTC_SLT_" + id, false, slText, endAgo, p.Sl, 0, slBrush, font, System.Windows.TextAlignment.Left, Brushes.Transparent, Brushes.Transparent, 0);
		}

		private void UpdatePanel()
		{
			StringBuilder sb = new StringBuilder();
			sb.AppendLine("FULL TRADE CHECKLIST");
			sb.AppendLine("G1 CLASIFICAR  " + (biasDir != 0 ? "[OK] " : "[--] ") + biasText);
			sb.AppendLine("G2 CONFIRMAR   " + (gate2Ok ? "[OK] " : "[--] ") + gate2Text);
			sb.AppendLine("G3 EJECUTAR    " + (activePlan != null ? "[OK] " : "[--] ") + gate3Text);
			if (noTradeReason.Length > 0)
				sb.AppendLine("NO-TRADE: " + noTradeReason);
			sb.Append("Planes " + planCounter + " | TP2 " + statTp2 + " | TP1 " + statTp1 + " | SL " + statSl + " | Exp " + statExp);

			Brush text = Brushes.Gainsboro;
			if (noTradeReason.Length > 0)
				text = ShortBrush;
			else if (activePlan != null)
				text = activePlan.Dir > 0 ? LongBrush : ShortBrush;

			Draw.TextFixed(this, "FTC_Panel", sb.ToString(), TextPosition.TopLeft, text, new SimpleFont("Consolas", 12), Brushes.Transparent, Brushes.Black, 70);
		}

		private string Fmt(double price)
		{
			return Instrument.MasterInstrument.FormatPrice(price);
		}
		#endregion

		#region Properties
		// ---- Gate 1 ----
		[Range(1, 30)]
		[Display(Name = "Vecinos (k)", Description = "Cantidad de vecinos más parecidos que votan la dirección.", Order = 1, GroupName = "1. Clasificar (sesgo)")]
		public int KNeighbors { get; set; }

		[Range(200, 20000)]
		[Display(Name = "Barras de entrenamiento", Description = "Historial máximo (en barras) contra el que se compara la situación actual.", Order = 2, GroupName = "1. Clasificar (sesgo)")]
		public int TrainingBars { get; set; }

		[Range(1, 50)]
		[Display(Name = "Horizonte de etiqueta", Description = "Barras hacia adelante usadas para etiquetar cada muestra (sube/baja).", Order = 3, GroupName = "1. Clasificar (sesgo)")]
		public int LabelHorizon { get; set; }

		[Range(1, 50)]
		[Display(Name = "Paso de muestreo", Description = "Cada cuántas barras se toma una muestra de entrenamiento (reduce correlación y costo).", Order = 4, GroupName = "1. Clasificar (sesgo)")]
		public int SampleStep { get; set; }

		[Range(1, 30)]
		[Display(Name = "Consenso mínimo", Description = "Votos netos mínimos (largos - cortos) entre los k vecinos para declarar sesgo.", Order = 5, GroupName = "1. Clasificar (sesgo)")]
		public int MinConsensus { get; set; }

		[Display(Name = "Filtro de chop", Description = "Sin sesgo cuando el Efficiency Ratio es bajo (precio picado).", Order = 6, GroupName = "1. Clasificar (sesgo)")]
		public bool UseChopFilter { get; set; }

		[Range(5, 200)]
		[Display(Name = "Período de chop (ER)", Description = "Barras del Efficiency Ratio.", Order = 7, GroupName = "1. Clasificar (sesgo)")]
		public int ChopPeriod { get; set; }

		[Range(0.0, 1.0)]
		[Display(Name = "Umbral de chop (ER)", Description = "Por debajo de este valor el mercado se considera chop. 0 = chop puro, 1 = tendencia limpia.", Order = 8, GroupName = "1. Clasificar (sesgo)")]
		public double ChopThreshold { get; set; }

		[Display(Name = "Filtro de volatilidad", Description = "Sin sesgo cuando la volatilidad reciente (ATR rápido) es baja frente a la lenta.", Order = 9, GroupName = "1. Clasificar (sesgo)")]
		public bool UseVolatilityFilter { get; set; }

		[Range(0.1, 3.0)]
		[Display(Name = "Ratio mínimo de volatilidad", Description = "ATR(5) / ATR(50) mínimo para permitir sesgo.", Order = 10, GroupName = "1. Clasificar (sesgo)")]
		public double MinVolRatio { get; set; }

		[Display(Name = "Sombrear zonas de chop", Description = "Pinta el fondo de las barras sin sesgo por chop/volatilidad baja.", Order = 11, GroupName = "1. Clasificar (sesgo)")]
		public bool ShowChopShading { get; set; }

		// ---- Gate 2 ----
		[Range(1, 50)]
		[Display(Name = "Fuerza del swing", Description = "Barras a cada lado para confirmar un swing high/low (estructura y liquidez).", Order = 1, GroupName = "2. Confirmar (estructura)")]
		public int SwingStrength { get; set; }

		[Display(Name = "Usar FVG como PD array", Description = "Además de Breaker Blocks, acepta Fair Value Gaps como zona de reacción.", Order = 2, GroupName = "2. Confirmar (estructura)")]
		public bool UseFvg { get; set; }

		[Range(10, 5000)]
		[Display(Name = "Vida máxima de zona (barras)", Description = "Una zona sin usar se descarta después de estas barras.", Order = 3, GroupName = "2. Confirmar (estructura)")]
		public int ZoneMaxAge { get; set; }

		[Range(0.5, 20.0)]
		[Display(Name = "Alto máximo de zona (ATR)", Description = "Descarta order blocks más altos que este múltiplo del ATR.", Order = 4, GroupName = "2. Confirmar (estructura)")]
		public double MaxZoneAtr { get; set; }

		[Display(Name = "Dibujar zonas", Description = "Dibuja los Breaker Blocks / FVG activos y los que originaron una señal.", Order = 5, GroupName = "2. Confirmar (estructura)")]
		public bool ShowZones { get; set; }

		// ---- Gate 3 ----
		[Range(0.0, 5.0)]
		[Display(Name = "Colchón del SL (ATR)", Description = "Distancia extra más allá de la zona para colocar el SL.", Order = 1, GroupName = "3. Ejecutar (plan)")]
		public double SlBufferAtr { get; set; }

		[Range(0.0, 5.0)]
		[Display(Name = "Stop mínimo (ATR)", Description = "Distancia mínima entre Entry y SL.", Order = 2, GroupName = "3. Ejecutar (plan)")]
		public double MinStopAtr { get; set; }

		[Range(0.5, 20.0)]
		[Display(Name = "Riesgo máximo (ATR)", Description = "Si el SL queda más lejos que este múltiplo del ATR no se traza plan (WAIT).", Order = 3, GroupName = "3. Ejecutar (plan)")]
		public double MaxRiskAtr { get; set; }

		[Range(0.1, 10.0)]
		[Display(Name = "R:R mínimo para TP1", Description = "El TP1 es la liquidez sin barrer más cercana que ofrezca al menos este R:R.", Order = 4, GroupName = "3. Ejecutar (plan)")]
		public double MinRR { get; set; }

		[Range(0.5, 20.0)]
		[Display(Name = "TP2 de respaldo (R)", Description = "R múltiplo usado para el TP2 si no hay una segunda liquidez por barrer.", Order = 5, GroupName = "3. Ejecutar (plan)")]
		public double Tp2FallbackR { get; set; }

		[Display(Name = "Exigir liquidez por barrer", Description = "Sin ningún PD array/swing por barrer en la dirección del trade => WAIT. Si se desactiva, usa TP en múltiplos de R.", Order = 6, GroupName = "3. Ejecutar (plan)")]
		public bool RequireLiquidityTarget { get; set; }

		[Range(5, 2000)]
		[Display(Name = "Vigencia del plan (barras)", Description = "Un plan sin resolverse se da por expirado después de estas barras.", Order = 7, GroupName = "3. Ejecutar (plan)")]
		public int PlanMaxBars { get; set; }

		[Display(Name = "Alertas", Description = "Dispara una alerta de NinjaTrader cuando se traza un plan (solo en tiempo real).", Order = 8, GroupName = "3. Ejecutar (plan)")]
		public bool EnableAlerts { get; set; }

		// ---- No-trade ----
		[Range(-14, 14)]
		[Display(Name = "Desfase del gráfico vs. Nueva York (h)", Description = "Horas de diferencia entre la hora del gráfico y la hora de Nueva York (ET). 0 si el gráfico está en ET; p. ej. +6 para España peninsular. Todas las horas de abajo se escriben en hora de Nueva York.", Order = 1, GroupName = "4. No trade")]
		public int ChartOffsetHours { get; set; }

		[Display(Name = "Filtro de noticias", Description = "Bloquea señales alrededor de las noticias listadas.", Order = 2, GroupName = "4. No trade")]
		public bool UseNewsFilter { get; set; }

		[Display(Name = "Noticias (ET)", Description = "Separadas por ';'. Formato 'yyyy-MM-dd HH:mm' (única vez) o 'HH:mm' (todos los días). Ej: 2026-12-05 08:30;10:00", Order = 3, GroupName = "4. No trade")]
		public string NewsTimes { get; set; }

		[Range(0, 240)]
		[Display(Name = "Minutos antes de la noticia", Description = "Ventana de bloqueo previa.", Order = 4, GroupName = "4. No trade")]
		public int NewsMinutesBefore { get; set; }

		[Range(0, 480)]
		[Display(Name = "Minutos después de la noticia", Description = "Ventana de bloqueo posterior.", Order = 5, GroupName = "4. No trade")]
		public int NewsMinutesAfter { get; set; }

		[Display(Name = "Filtro sesión nocturna", Description = "Bloquea señales en la sesión nocturna ilíquida.", Order = 6, GroupName = "4. No trade")]
		public bool UseOvernightFilter { get; set; }

		[PropertyEditor("NinjaTrader.Gui.Tools.TimeEditorKey")]
		[Display(Name = "Inicio nocturno (ET)", Description = "Hora de inicio de la sesión ilíquida (puede cruzar la medianoche).", Order = 7, GroupName = "4. No trade")]
		public DateTime OvernightStart { get; set; }

		[PropertyEditor("NinjaTrader.Gui.Tools.TimeEditorKey")]
		[Display(Name = "Fin nocturno (ET)", Description = "Hora de fin de la sesión ilíquida.", Order = 8, GroupName = "4. No trade")]
		public DateTime OvernightEnd { get; set; }

		[Display(Name = "Filtro FOMC", Description = "Bloquea la tarde de los días de decisión del FOMC.", Order = 9, GroupName = "4. No trade")]
		public bool UseFomcFilter { get; set; }

		[Display(Name = "Días de decisión FOMC", Description = "Fechas 'yyyy-MM-dd' (segundo día de reunión) separadas por ';'. Verifica en federalreserve.gov: las fechas futuras son tentativas.", Order = 10, GroupName = "4. No trade")]
		public string FomcDates { get; set; }

		[PropertyEditor("NinjaTrader.Gui.Tools.TimeEditorKey")]
		[Display(Name = "Inicio FOMC (ET)", Description = "Desde esta hora (ET) del día de decisión no se operan señales.", Order = 11, GroupName = "4. No trade")]
		public DateTime FomcStart { get; set; }

		[PropertyEditor("NinjaTrader.Gui.Tools.TimeEditorKey")]
		[Display(Name = "Fin FOMC (ET)", Description = "Hasta esta hora (ET) se bloquea.", Order = 12, GroupName = "4. No trade")]
		public DateTime FomcEnd { get; set; }

		// ---- Visual ----
		[Display(Name = "Mostrar panel", Description = "Muestra el checklist de las 3 compuertas en la esquina del gráfico.", Order = 1, GroupName = "5. Visual")]
		public bool ShowPanel { get; set; }

		[XmlIgnore]
		[Display(Name = "Color largo / soporte", Order = 2, GroupName = "5. Visual")]
		public Brush LongBrush { get; set; }

		[Browsable(false)]
		public string LongBrushSerialize
		{
			get { return Serialize.BrushToString(LongBrush); }
			set { LongBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Color corto / resistencia", Order = 3, GroupName = "5. Visual")]
		public Brush ShortBrush { get; set; }

		[Browsable(false)]
		public string ShortBrushSerialize
		{
			get { return Serialize.BrushToString(ShortBrush); }
			set { ShortBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Color de entrada", Order = 4, GroupName = "5. Visual")]
		public Brush EntryBrush { get; set; }

		[Browsable(false)]
		public string EntryBrushSerialize
		{
			get { return Serialize.BrushToString(EntryBrush); }
			set { EntryBrush = Serialize.StringToBrush(value); }
		}

		// ---- Salidas para Strategies ----
		/// <summary>Sesgo de la barra: +1 largo, -1 corto, 0 sin sesgo.</summary>
		[Browsable(false)]
		[XmlIgnore]
		public Series<int> BiasSeries
		{
			get { Update(); return biasSeries; }
		}

		/// <summary>Señal completa (3 compuertas OK): +1 largo, -1 corto, 0 nada.</summary>
		[Browsable(false)]
		[XmlIgnore]
		public Series<int> SignalSeries
		{
			get { Update(); return signalSeries; }
		}
		#endregion
	}
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private FullTradeChecklist[] cacheFullTradeChecklist;
		public FullTradeChecklist FullTradeChecklist()
		{
			return FullTradeChecklist(Input);
		}

		public FullTradeChecklist FullTradeChecklist(ISeries<double> input)
		{
			if (cacheFullTradeChecklist != null)
				for (int idx = 0; idx < cacheFullTradeChecklist.Length; idx++)
					if (cacheFullTradeChecklist[idx] != null && cacheFullTradeChecklist[idx].EqualsInput(input))
						return cacheFullTradeChecklist[idx];
			return CacheIndicator<FullTradeChecklist>(new FullTradeChecklist(), input, ref cacheFullTradeChecklist);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.FullTradeChecklist FullTradeChecklist()
		{
			return indicator.FullTradeChecklist(Input);
		}

		public Indicators.FullTradeChecklist FullTradeChecklist(ISeries<double> input )
		{
			return indicator.FullTradeChecklist(input);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.FullTradeChecklist FullTradeChecklist()
		{
			return indicator.FullTradeChecklist(Input);
		}

		public Indicators.FullTradeChecklist FullTradeChecklist(ISeries<double> input )
		{
			return indicator.FullTradeChecklist(input);
		}
	}
}

#endregion
