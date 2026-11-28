# Analytics ML

Hexagonal layout: ports in `Domain/Ports.cs`, ML.NET adapters in `Infrastructure/`, orchestration in `Application/`, REST in `Interfaces/`.

| Port | Adapter | Notes |
|---|---|---|
| `ITemperatureForecaster` | `MlNetSsaForecaster` | SSA (window 96 = 24 h at 15 min, rank 10), prediction intervals, per-equipment model stored in `ml_models` |
| `IAnomalyDetector` | `MlNetAnomalyDetector` | SR-CNN spikes, SSA change points (hourly means), 24 h-mean drift; `DoorOpenRule` is an extra rule-based kind |
| `IMaintenanceRiskModel` | `MlNetMaintenanceRiskModel` (FastTree) / `RuleBasedMaintenanceRiskModel` | rules are the fallback when no model exists or telemetry is insufficient |

Data prep (`Domain/SeriesPrep.cs`): mean-resample to a 15 min grid, forward-fill gaps up to 8 steps, otherwise keep only the most
recent contiguous run; too short or not recent -> `insufficientData`. Slopes are per HOUR on real timestamps.

**The risk classifier is trained on synthetic data.** Labels come from the deterministic `SeriesGenerator` fault injection
(`Synthetic/SyntheticRiskData.cs`): label = "drift reaches +3 degC within 7 days" for units already degrading. It has not seen real work orders, so
treat `riskScore` as a calibrated-on-simulator signal, not a measured failure probability. `age` carries no signal in the synthetic set.
Replace/augment with real corrective work-order labels as they accumulate (retrain via `POST /analytics/models/retrain`).

Training runs in `ModelTrainingHostedService` (daily at `ML__TrainingAtUtc`) or via the admin endpoint, never on a read request.
A read refits on the fly only when the stored model is missing or older than its 72 h horizon.
