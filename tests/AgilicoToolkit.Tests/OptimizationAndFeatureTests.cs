using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgilicoToolkit.Tests;

[TestClass]
public class OptimizationAndFeatureTests
{
    [TestMethod]
    public void PingTracker_CalculatePercentileFromSorted_ComputesP95AndP99Accurately()
    {
        var samples = new List<long>();
        for (long i = 1; i <= 100; i++)
        {
            samples.Add(i);
        }

        double p95 = agilicomsptoolkit.PingTracker.CalculatePercentileFromSorted(samples, 95);
        double p99 = agilicomsptoolkit.PingTracker.CalculatePercentileFromSorted(samples, 99);

        Assert.AreEqual(95.05, p95, 0.01);
        Assert.AreEqual(99.01, p99, 0.01);
        Assert.AreEqual(0.0, agilicomsptoolkit.PingTracker.CalculatePercentileFromSorted(Array.Empty<long>(), 95));
        Assert.AreEqual(42.0, agilicomsptoolkit.PingTracker.CalculatePercentileFromSorted(new long[] { 42 }, 95));
    }

    [TestMethod]
    public void VoipTools_AssessVoipReadiness_DiagnosesQualityAndBottlenecks()
    {
        var excellent = agilicomsptoolkit.VoipTools.AssessVoipReadiness(latencyMs: 18, jitterMs: 2, lossPercentage: 0);
        Assert.IsTrue(excellent.IsVoiceReady);
        Assert.AreEqual("Excellent (Toll Quality)", excellent.QualityGrade);
        Assert.AreEqual("None", excellent.PrimaryBottleneck);
        Assert.IsTrue(excellent.MosScore >= 4.1);

        var lossy = agilicomsptoolkit.VoipTools.AssessVoipReadiness(latencyMs: 25, jitterMs: 3, lossPercentage: 8.5);
        Assert.IsFalse(lossy.IsVoiceReady);
        Assert.AreEqual("Packet Loss", lossy.PrimaryBottleneck);
        Assert.IsTrue(lossy.Recommendation.Contains("DSCP EF", StringComparison.Ordinal));

        var jittery = agilicomsptoolkit.VoipTools.AssessVoipReadiness(latencyMs: 30, jitterMs: 45, lossPercentage: 0);
        Assert.AreEqual("Jitter", jittery.PrimaryBottleneck);
        Assert.IsTrue(jittery.Recommendation.Contains("QoS/WMM", StringComparison.Ordinal));

        var highLatency = agilicomsptoolkit.VoipTools.AssessVoipReadiness(latencyMs: 240, jitterMs: 5, lossPercentage: 0);
        Assert.AreEqual("Latency", highLatency.PrimaryBottleneck);
        Assert.IsTrue(highLatency.Recommendation.Contains("PoPs", StringComparison.Ordinal));
    }

    [TestMethod]
    public void NetworkEngine_BuildDiagnosticSummary_GeneratesScoreGradeAndRemediations()
    {
        bool[] selected = { true, true, true, true, true, true, true, true, true, true };
        bool[] results = { true, true, true, false, true, true, true, false, false, true };
        long[] durations = { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 };

        var summary = agilicomsptoolkit.NetworkEngine.BuildDiagnosticSummary(
            selected, results, durations, publicIpAddress: "203.0.113.10", downloadMbps: 120.5, uploadMbps: 45.2);

        // Total weighted = 100 (Agilico STUN has weight 0), failed SIP ALG (15) + RTP (15) = 70
        Assert.AreEqual(70, summary.Score);
        Assert.AreEqual("Fair", summary.Grade);
        Assert.IsFalse(summary.AllPassed);
        Assert.AreEqual(2, summary.Remediations.Count);
        Assert.IsTrue(summary.Remediations[0].Contains("SIP ALG", StringComparison.Ordinal));
        Assert.IsTrue(summary.Remediations[1].Contains("DSCP EF", StringComparison.Ordinal));

        string md = summary.ToMarkdown();
        Assert.IsTrue(md.Contains("70/100 - Fair", StringComparison.Ordinal));
        Assert.IsTrue(md.Contains("203.0.113.10", StringComparison.Ordinal));
        Assert.IsTrue(md.Contains("Recommended Remediations", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task NetworkEngine_RunDiagnosticsAsync_SimulationPopulatesLastDiagnosticSummary()
    {
        var engine = new agilicomsptoolkit.NetworkEngine
        {
            IsSimulationMode = true
        };

        bool passed = await engine.RunDiagnosticsAsync();
        Assert.IsTrue(passed);
        Assert.IsNotNull(engine.LastDiagnosticSummary);
        Assert.AreEqual(100, engine.LastDiagnosticSummary.Score);
        Assert.AreEqual("Excellent", engine.LastDiagnosticSummary.Grade);
        Assert.AreEqual(10, engine.LastDiagnosticSummary.Checks.Count);
    }
}
