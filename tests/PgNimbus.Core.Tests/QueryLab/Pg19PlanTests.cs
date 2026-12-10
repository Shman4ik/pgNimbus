using PgNimbus.Core.Query;
using PgNimbus.Core.QueryLab;

namespace PgNimbus.Core.Tests.QueryLab;

/// <summary>
/// PostgreSQL 19's plans (<see cref="RealPlans19"/>) read like the 17 ones: the IO
/// option's per-node figures, the new WAL counters and Memoize's estimates land on the
/// node that printed them, in either format, and a JSON plan still compares as no change
/// with its text twin.
/// </summary>
public class Pg19PlanTests
{
    private static ExplainResult Read(string plan) => ExplainService.Import(plan).Result;

    private static IEnumerable<PlanDiffNode> All(IEnumerable<PlanDiffNode> nodes) =>
        nodes.SelectMany(n => new[] { n }.Concat(All(n.Children)));

    private static IEnumerable<ExplainNode> Nodes(ExplainNode node) =>
        new[] { node }.Concat(node.Children.SelectMany(Nodes));

    private static ExplainNode Single(ExplainResult result, string nodeType) =>
        Nodes(result.Root).Single(n => n.NodeType == nodeType);

    private static string? Detail(ExplainNode node, string key) =>
        node.Details.FirstOrDefault(d => d.Key == key).Value;

    [Test]
    [Arguments("before")]
    [Arguments("after")]
    [Arguments("memoize")]
    public async Task A_json_plan_and_its_text_twin_compare_as_no_change(string which)
    {
        var (json, text) = which switch
        {
            "before" => (RealPlans19.BeforeJson, RealPlans19.BeforeText),
            "after" => (RealPlans19.AfterJson, RealPlans19.AfterText),
            _ => (RealPlans19.MemoizeJson, RealPlans19.MemoizeText),
        };
        var diff = PlanDiff.Build(Read(json), Read(text));

        await Assert.That(All(diff.Roots).Select(n => n.Change).Distinct()).IsEquivalentTo([PlanNodeChange.Same]);
        await Assert.That(diff.ShapeChanged).IsFalse();
    }

    [Test]
    [Arguments("before")]
    [Arguments("after")]
    [Arguments("memoize")]
    public async Task A_json_plan_compares_as_no_change_with_its_formatted_text(string which)
    {
        var json = which switch
        {
            "before" => RealPlans19.BeforeJson,
            "after" => RealPlans19.AfterJson,
            _ => RealPlans19.MemoizeJson,
        };
        var result = Read(json);
        var diff = PlanDiff.Build(result, Read(ExplainTextFormatter.Format(result)));

        await Assert.That(diff.Same).IsEqualTo(diff.Roots.Sum(r => All([r]).Count()));
    }

    [Test]
    public async Task The_IO_figures_stay_on_the_scan_that_printed_them_in_both_formats()
    {
        var fromJson = Single(Read(RealPlans19.BeforeJson), "Seq Scan");
        var fromText = Single(Read(RealPlans19.BeforeText), "Seq Scan");

        await Assert.That(Detail(fromJson, "I/O Count")).IsEqualTo("576");
        await Assert.That(Detail(fromJson, "Max Prefetch Distance")).IsEqualTo("90");
        await Assert.That(Detail(fromText, "I/O Count")).IsEqualTo("718");
        await Assert.That(Detail(fromText, "Average Prefetch Distance")).IsEqualTo("50.60");

        // The scan's buffers are still read, IO lines or not, and the worker's
        // deeper-indented I/O line didn't start a node of its own.
        await Assert.That(Detail(fromText, "Shared Read Blocks")).IsEqualTo("2942");
        await Assert.That(fromText.Details.Count(d => d.Key == "I/O Count")).IsEqualTo(1);
        await Assert.That(Detail(fromText, "Worker 0 I/O")).IsEqualTo("count=345 waits=6 size=3.92 in-progress=12.86");
        await Assert.That(Nodes(Read(RealPlans19.BeforeText).Root).Count()).IsEqualTo(Nodes(Read(RealPlans19.BeforeJson).Root).Count());
    }

    [Test]
    public async Task Memoize_keeps_its_estimates_and_the_text_reads_the_settings()
    {
        var fromJson = Single(Read(RealPlans19.MemoizeJson), "Memoize");
        await Assert.That(Detail(fromJson, "Estimated Hit Percent")).IsEqualTo("11.84");

        var text = Read(RealPlans19.MemoizeText);
        var fromText = Single(text, "Memoize");
        await Assert.That(Detail(fromText, "Estimated Hit Percent")).IsEqualTo("11.84");
        await Assert.That(Detail(fromText, "Cache Hits")).IsEqualTo("2467");
        await Assert.That(text.Capture.Settings!.Select(s => s.Key))
            .IsEquivalentTo(["enable_hashjoin", "enable_mergejoin", "max_parallel_workers_per_gather"]);
    }

    [Test]
    public async Task The_formatted_text_folds_the_IO_figures_onto_psqls_two_lines()
    {
        var text = ExplainTextFormatter.Format(Read(RealPlans19.BeforeJson));

        await Assert.That(text).Contains("Prefetch: avg=67.03 max=90 capacity=94");
        await Assert.That(text).Contains("I/O: count=576 waits=19 size=5.11 in-progress=12.89");
        await Assert.That(text).DoesNotContain("I/O Count:");
        // WAL counters that are all zero print nothing, as in psql.
        await Assert.That(text).DoesNotContain("WAL");
    }

    [Test]
    public async Task A_19_before_and_after_compare_like_the_17_ones()
    {
        var comparison = PlanComparison.Compare(
            new PlanSide(Read(RealPlans19.BeforeJson), "19.0", "test", "q"),
            new PlanSide(Read(RealPlans19.AfterJson), "19.0", "test", "q"));

        await Assert.That(comparison.Diff.Roots.Count).IsGreaterThan(0);
        await Assert.That(PlanAnalyzer.Analyze(Read(RealPlans19.MemoizeJson))).IsNotNull();
    }
}
