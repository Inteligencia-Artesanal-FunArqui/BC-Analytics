using System.Text.Json;
using Microsoft.ML;
using Microsoft.ML.Data;
using Microsoft.ML.Trainers.FastTree;
using OsitoPolar.Analytics.Service.Ml.Domain;
using OsitoPolar.Analytics.Service.Ml.Synthetic;

namespace OsitoPolar.Analytics.Service.Ml.Infrastructure;

/// <summary>Hand-written scoring kept as the fallback when no trained model exists or inputs are insufficient.</summary>
public sealed class RuleBasedMaintenanceRiskModel : IMaintenanceRiskModel
{
    public const string Kind = "rule_based";

    public RiskPrediction Predict(MaintenanceFeatures f)
    {
        var factors = new List<RiskFactor>();
        double points = 0;
        void Add(string feature, double value, double pts, string why) { points += pts; factors.Add(new RiskFactor(feature, value, pts / 100.0, why)); }

        if (f.TempStd > 3.0) Add(nameof(f.TempStd), f.TempStd, 40, $"High temperature variability ({f.TempStd:F1} degC) indicates equipment stress");
        else if (f.TempStd > 2.0) Add(nameof(f.TempStd), f.TempStd, 25, $"Moderate temperature variability ({f.TempStd:F1} degC)");
        else if (f.TempStd > 1.0) points += 10;

        if (f.TimeInRangePct < 50) Add(nameof(f.TimeInRangePct), f.TimeInRangePct, 30, $"Only {f.TimeInRangePct:F0}% of the time in the safe range");
        else if (f.TimeInRangePct < 70) Add(nameof(f.TimeInRangePct), f.TimeInRangePct, 20, $"{f.TimeInRangePct:F0}% of the time in the safe range");

        var ageYears = f.AgeDays / 365.0;
        if (ageYears > 5) Add(nameof(f.AgeDays), f.AgeDays, 20, $"Equipment age ({ageYears:F1} years) beyond typical service life");
        else if (ageYears > 3) Add(nameof(f.AgeDays), f.AgeDays, 10, $"Equipment age ({ageYears:F1} years): routine maintenance due");

        if (f.TrendSlopePerHour * 24 > 1.0) Add(nameof(f.TrendSlopePerHour), f.TrendSlopePerHour, 10, $"Temperature rising {f.TrendSlopePerHour * 24:F1} degC per day");

        var score = Math.Clamp(points / 100.0, 0, 1);
        var level = RiskLevels.FromScore(score);
        return new RiskPrediction(Math.Round(score, 3), level, level == RiskLevels.Critical ? 3 : level == RiskLevels.High ? 14 : 30,
            factors.OrderByDescending(x => x.Contribution).Take(3).ToList(), RiskLevels.ActionFor(level), Kind, 0);
    }
}

/// <summary>A fitted classifier plus the baselines needed to explain a single prediction.</summary>
public sealed class TrainedRiskModel
{
    public byte[] Model { get; set; } = [];
    public double[] HealthyMean { get; set; } = [];
    public double[] HealthyStd { get; set; } = [];
    /// <summary>Permutation importance (AUC drop) per feature, normalised to sum 1.</summary>
    public double[] Importance { get; set; } = [];

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this);
    public static TrainedRiskModel FromBytes(byte[] bytes) =>
        JsonSerializer.Deserialize<TrainedRiskModel>(bytes) ?? throw new InvalidOperationException("corrupt risk model blob");
}

public sealed record RiskTrainingResult(TrainedRiskModel Model, IReadOnlyDictionary<string, double> Metrics);

/// <summary>Row schema for ML.NET.</summary>
public sealed class RiskRow
{
    [VectorType(9)] public float[] Features { get; set; } = [];
    public bool Label { get; set; }
}

public sealed class RiskScoreRow
{
    public bool PredictedLabel { get; set; }
    public float Probability { get; set; }
    public float Score { get; set; }
}

/// <summary>FastTree binary classifier (managed code, no native deps) for "failure within 7 days".</summary>
public sealed class MaintenanceRiskTrainer
{
    public RiskTrainingResult Train(IReadOnlyList<RiskSample> train, IReadOnlyList<RiskSample> holdout)
    {
        var ml = new MLContext(seed: 1);
        var trainView = ml.Data.LoadFromEnumerable(train.Select(ToRow));
        var testView = ml.Data.LoadFromEnumerable(holdout.Select(ToRow));

        var trainer = ml.BinaryClassification.Trainers.FastTree(new FastTreeBinaryTrainer.Options
        {
            LabelColumnName = nameof(RiskRow.Label), FeatureColumnName = nameof(RiskRow.Features),
            NumberOfLeaves = 8, NumberOfTrees = 80, MinimumExampleCountPerLeaf = 10, LearningRate = 0.1,
            NumberOfThreads = 1, Seed = 1 // single thread: reproducible
        });
        var model = trainer.Fit(trainView);

        var eval = ml.BinaryClassification.Evaluate(model.Transform(testView), nameof(RiskRow.Label));
        var importance = Importances(ml, model, testView);

        var healthy = train.Where(s => !s.Label).Select(s => s.Features.ToArray()).ToList();
        var width = MaintenanceFeatures.Names.Length;
        var mean = new double[width];
        var std = new double[width];
        for (var i = 0; i < width; i++)
        {
            mean[i] = healthy.Average(h => h[i]);
            std[i] = Math.Max(1e-6, Math.Sqrt(healthy.Average(h => Math.Pow(h[i] - mean[i], 2))));
        }

        using var ms = new MemoryStream();
        ml.Model.Save(model, trainView.Schema, ms);
        var packed = new TrainedRiskModel { Model = ms.ToArray(), HealthyMean = mean, HealthyStd = std, Importance = importance };

        var metrics = new Dictionary<string, double>
        {
            ["auc"] = Math.Round(eval.AreaUnderRocCurve, 4),
            ["f1"] = Math.Round(eval.F1Score, 4),
            ["accuracy"] = Math.Round(eval.Accuracy, 4),
            ["precision"] = Math.Round(eval.PositivePrecision, 4),
            ["recall"] = Math.Round(eval.PositiveRecall, 4),
            ["train_samples"] = train.Count,
            ["train_positives"] = train.Count(s => s.Label),
            ["test_samples"] = holdout.Count,
            ["test_positives"] = holdout.Count(s => s.Label),
            ["synthetic"] = 1
        };
        return new RiskTrainingResult(packed, metrics);
    }

    private static double[] Importances<T>(MLContext ml, ISingleFeaturePredictionTransformer<T> model, IDataView testView) where T : class
    {
        var width = MaintenanceFeatures.Names.Length;
        try
        {
            var pfi = ml.BinaryClassification.PermutationFeatureImportance(model, testView, permutationCount: 3);
            var drop = new double[width];
            for (var i = 0; i < width; i++) drop[i] = Math.Max(0, -pfi[i].AreaUnderRocCurve.Mean);
            var sum = drop.Sum();
            return sum > 1e-9 ? drop.Select(d => d / sum).ToArray() : Enumerable.Repeat(1.0 / width, width).ToArray();
        }
        catch
        {
            return Enumerable.Repeat(1.0 / width, width).ToArray();
        }
    }

    private static RiskRow ToRow(RiskSample s) => new() { Features = s.Features.ToArray(), Label = s.Label };
}

/// <summary>Serves a trained classifier. The prediction engine is not thread-safe, so access is serialised (tiny model).</summary>
public sealed class MlNetMaintenanceRiskModel : IMaintenanceRiskModel
{
    public const string Kind = "ml";
    private readonly TrainedRiskModel _m;
    private readonly int _version;
    private readonly MLContext _ml = new(seed: 1);
    private readonly PredictionEngine<RiskRow, RiskScoreRow> _engine;
    private readonly object _gate = new();

    public MlNetMaintenanceRiskModel(TrainedRiskModel model, int version)
    {
        _m = model;
        _version = version;
        using var ms = new MemoryStream(model.Model);
        var transformer = _ml.Model.Load(ms, out _);
        _engine = _ml.Model.CreatePredictionEngine<RiskRow, RiskScoreRow>(transformer);
    }

    public RiskPrediction Predict(MaintenanceFeatures f)
    {
        var x = f.ToArray();
        RiskScoreRow r;
        lock (_gate) r = _engine.Predict(new RiskRow { Features = x });
        var p = Math.Clamp((double)r.Probability, 0, 1);
        var level = RiskLevels.FromScore(p);

        var factors = new List<RiskFactor>();
        for (var i = 0; i < x.Length; i++)
        {
            var z = (x[i] - _m.HealthyMean[i]) / _m.HealthyStd[i];
            var contribution = _m.Importance[i] * Math.Min(Math.Abs(z), 5);
            factors.Add(new RiskFactor(MaintenanceFeatures.Names[i], Math.Round(x[i], 4), Math.Round(contribution, 4),
                Describe(MaintenanceFeatures.Names[i], x[i], z)));
        }
        var top = level == RiskLevels.Low
            ? []
            : factors.Where(c => c.Contribution > 0.02).OrderByDescending(c => c.Contribution).Take(3).ToList();
        return new RiskPrediction(Math.Round(p, 3), level, SyntheticRiskData.LabelWindowDays, top, RiskLevels.ActionFor(level), Kind, _version);
    }

    private static string Describe(string feature, double value, double z)
    {
        var dir = z >= 0 ? "above" : "below";
        return $"{feature} = {value:G4} ({Math.Abs(z):F1} sd {dir} healthy baseline)";
    }
}
