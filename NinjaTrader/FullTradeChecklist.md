# Full Trade Checklist — Indicador para NinjaTrader 8

`Indicators/FullTradeChecklist.cs` es un **Indicator** de NinjaScript (no envía órdenes) que implementa el checklist de tres compuertas de la infografía *"Full Trade Checklist. On Any Symbol."*:

> No se imprime nada hasta que sesgo, estructura de mercado y lógica de riesgo coinciden.

Calcula **al cierre de vela** (`Calculate.OnBarClose`), así que una señal ya impresa no se repinta.

## Las 3 compuertas

| Compuerta | Pregunta de la infografía | Qué hace el indicador |
|---|---|---|
| **G1 · Clasificar** | ¿El precio está en chop? ¿El modelo tiene un sesgo claro? | Clasificador **k-NN con distancia Lorentziana** (`d = Σ ln(1 + |xᵢ − yᵢ|)`) sobre 5 features (RSI, CCI, ADX, Efficiency Ratio, posición estocástica). Cada vecino vota la dirección que tomó el precio `Horizonte` barras después. Se filtra por **chop** (Efficiency Ratio bajo) y **volatilidad** (ATR rápido vs. lento). En chop => **SIN SESGO** y el fondo se sombrea de gris. |
| **G2 · Confirmar** | ¿Hay un draw tipo Breaker Block o PD array? ¿El precio reaccionó? | Detecta **Order Blocks** tras rupturas de estructura; cuando un OB falla (cierre al otro lado) pasa a ser **Breaker Block**. También acepta **FVG** como PD array (opcional). Solo cuenta una **reacción** alineada con el sesgo: la vela entra en la zona, cierra pasada su mitad y con cuerpo a favor. |
| **G3 · Ejecutar** | ¿Hay PD arrays por barrer? ¿Plan completo? Si no, **WAIT** | Con sesgo + reacción traza **Entry, SL, TP1 y TP2** con R:R. El SL va más allá de la zona (+ colchón en ATR); los TP se colocan en **liquidez sin barrer** (swings no tomados) en la dirección del trade. Sin liquidez por barrer, o con un stop demasiado amplio => **ESPERAR** y no se dibuja plan. |

El panel de la esquina superior izquierda muestra el estado de cada compuerta (`[OK]` / `[--]`), el motivo de espera y un contador de planes (TP2 / TP1 / SL / expirados).

## Filtros NO TRADE

Replican el pie de la infografía. Mientras estén activos no se emite ningún plan nuevo y el panel muestra el motivo.

- **Noticias red folder**: NinjaScript no expone un calendario económico, así que las horas se cargan a mano en `Noticias (ET)`. Formato `yyyy-MM-dd HH:mm` (una vez) o `HH:mm` (todos los días), separadas por `;`. Ejemplo: `2026-12-05 08:30;2026-12-10 08:30`. Ventana configurable (por defecto 15 min antes / 30 min después).
- **Sesión nocturna ilíquida**: por defecto 18:00 → 08:00 ET (cruza la medianoche). Ajusta a tu mercado.
- **Tarde de FOMC**: días de decisión precargados (2025–2027) y bloqueo de 12:00 a 17:00 ET.
  - Las fechas 2026 están confirmadas por la Fed; las de 2027 son **tentativas** (la Fed las revisó en noviembre de 2026) y la reunión del 27-oct-2027 está dedicada a estrategia, no a una decisión estándar. Verifícalas en [federalreserve.gov](https://www.federalreserve.gov/monetarypolicy/fomccalendars.htm).

**Zona horaria:** todas las horas de los filtros se escriben en **hora de Nueva York (ET)**. Si tu gráfico no está en ET, pon en `Desfase del gráfico vs. Nueva York` la diferencia en horas (p. ej. `+6` para España peninsular). El desfase es fijo: durante las semanas en que EE. UU. y tu país cambian de horario en fechas distintas, ajústalo a mano.

## Parámetros principales

| Grupo | Parámetro | Default | Descripción |
|---|---|---|---|
| 1. Clasificar | Vecinos (k) | 8 | Vecinos que votan. |
| | Barras de entrenamiento | 2000 | Historial contra el que se compara. |
| | Horizonte de etiqueta | 4 | Barras hacia adelante para etiquetar cada muestra. |
| | Paso de muestreo | 4 | Toma 1 muestra cada N barras. |
| | Consenso mínimo | 4 | Votos netos (largos − cortos) para declarar sesgo (4 de 8 netos = 6 vecinos de acuerdo). |
| | Umbral de chop (ER) | 0.25 | Por debajo => chop. |
| | Ratio mínimo de volatilidad | 0.7 | ATR(5)/ATR(50) mínimo. |
| 2. Confirmar | Fuerza del swing | 5 | Barras a cada lado del pivote. |
| | Usar FVG como PD array | true | Además de Breaker Blocks. |
| | Vida máxima de zona | 300 | Barras antes de descartar una zona sin usar. |
| 3. Ejecutar | Colchón del SL (ATR) | 0.25 | Distancia extra más allá de la zona. |
| | Riesgo máximo (ATR) | 3.0 | Más allá => WAIT. |
| | R:R mínimo para TP1 | 1.0 | El TP1 es la liquidez más cercana con al menos este R:R. |
| | Exigir liquidez por barrer | true | Si se apaga, usa TP en múltiplos de R. |
| | Vigencia del plan | 150 | Barras hasta marcar el plan como expirado. |

## Instalación en NinjaTrader 8

1. Copia `Indicators/FullTradeChecklist.cs` a `Documentos\NinjaTrader 8\bin\Custom\Indicators\`.
2. Abre **New → NinjaScript Editor** y compila con **F5** (NinjaTrader regenera la región `NinjaScript generated code`).
3. En un gráfico: clic derecho → **Indicators…** → `FullTradeChecklist`.

Con el timeframe y el instrumento que uses, deja que cargue suficiente historial (el clasificador necesita al menos ~100 barras para empezar y rinde mejor con 1 000+).

## Uso desde una Strategy

El indicador expone dos series para automatizar sin duplicar lógica:

```csharp
var ftc = FullTradeChecklist();
if (ftc.SignalSeries[0] == 1)  { /* largo: usa Close[0] como Entry y toma SL/TP del plan */ }
if (ftc.BiasSeries[0]   == -1) { /* sesgo corto */ }
```

> Los niveles Entry/SL/TP se dibujan en el gráfico; las series solo exponen sesgo (`BiasSeries`) y señal (`SignalSeries`). Si quieres operar los niveles desde una Strategy, el siguiente paso natural es exponerlos como series.

## Alcance y límites

- **Validación realizada:** el archivo se compiló y se ejecutó con 20 000 barras sintéticas contra *stubs* de la API de NinjaTrader (Mono). Se comprobó que los planes siempre cumplen `SL < Entry < TP1 < TP2` (o inverso), que ninguna señal cae en una ventana de no-trade y que no hay accesos fuera de rango. **No se ha compilado dentro de NinjaTrader 8 real ni probado con datos de mercado**: compila primero con F5 y revisa los mensajes del editor.
- **No es una réplica del modelo de la infografía.** Se implementa el *método* descrito (clasificación Lorentziana + filtros + estructura + plan), con definiciones concretas de Breaker Block, PD array y reacción que son interpretaciones razonables, no las del autor original.
- **No es una promesa de rentabilidad.** Los resultados sobre datos sintéticos no dicen nada sobre un edge real. Antes de operar, evalúa el indicador con *Market Replay* o historial real de tu instrumento.
- Un plan se resuelve con el criterio conservador de que, si SL y TP caen en la misma vela, gana el SL.

## Ideas siguientes

- Convertirlo en **Strategy** (`EnterLong`/`EnterShort` con SL/TP1/TP2 y gestión parcial).
- Exponer Entry/SL/TP como series y añadir un backtest con las estadísticas del panel.
- Añadir Order Blocks sin fallar y *equal highs/lows* como PD arrays adicionales para G2 y como objetivos para G3.
