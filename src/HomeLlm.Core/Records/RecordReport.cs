using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace HomeLlm.Core.Records;

public static class RecordReport
{
    public static string Build(RecordSet set, TimeSpan sampleInterval)
    {
        var times = set.Events.Select(e => e.At).Concat(set.Requests.Select(r => r.At)).Concat(set.Samples.Select(s => s.At)).ToList();
        if (times.Count == 0)
        {
            return "No records in this period.";
        }
        var text = new StringBuilder();
        var first = times.Min();
        var last = times.Max();
        text.AppendLine(Invariant($"Period    {first:yyyy-MM-dd HH:mm} to {last:yyyy-MM-dd HH:mm} ({(last - first).TotalHours:0.0} h)"));

        var unclean = new List<DateTimeOffset>();
        var open = false;
        foreach (var e in set.Events.Where(e => e.Type is "start" or "stop"))
        {
            if (e.Type == "start" && open)
            {
                unclean.Add(e.At);
            }
            open = e.Type == "start";
        }
        text.AppendLine(Invariant($"Service   starts {Count(set, "start")}, ended without a clean stop {unclean.Count}")
            + (unclean.Count > 0 ? $" (restarted at {string.Join(", ", unclean.Select(t => t.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)))})" : ""));

        var ready = Of(set, "ready").ToList();
        text.Append(Invariant($"Engine    loads {Count(set, "load")}, ready {ready.Count}"));
        if (ready.Count > 0)
        {
            text.Append(Invariant($" (load p50 {Percentile(ready.Select(e => Field(e, "seconds")), 50):0} s, retried {ready.Count(e => Field(e, "attempt") > 1)})"));
        }
        text.AppendLine(Invariant($", load failures {Count(set, "loadFailed")}, crashes {Count(set, "crash")}, failed {Count(set, "failed")}, stops {Count(set, "stopped")}"));
        foreach (var crash in Of(set, "crash").TakeLast(5))
        {
            var data = Data(crash);
            text.AppendLine(Invariant($"          crash {crash.At:MM-dd HH:mm} code {data?["code"]} -> {data?["action"]}"));
        }
        foreach (var failure in Of(set, "loadFailed").TakeLast(3))
        {
            text.AppendLine(Invariant($"          load failure {failure.At:MM-dd HH:mm}: {Short(Data(failure)?["error"]?.ToString())}"));
        }

        var ok = set.Requests.Where(r => r.Status == 200).ToList();
        var failed = set.Requests.Where(r => r.Status != 200).ToList();
        text.Append(Invariant($"Requests  {set.Requests.Count}, ok {ok.Count}"));
        if (failed.Count > 0)
        {
            text.Append(", errors " + string.Join(" ", failed.GroupBy(r => r.Status).OrderBy(g => g.Key).Select(g => Invariant($"{g.Key}x{g.Count()}"))));
        }
        text.AppendLine();
        foreach (var group in ok.GroupBy(Label).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var list = group.ToList();
            var total = list.Select(r => r.TotalMs / 1000).ToList();
            text.AppendLine(Invariant($"  {group.Key,-12} n={list.Count,-6} total p50 {Percentile(total, 50):0.0} s  p95 {Percentile(total, 95):0.0} s  max {total.Max():0.0} s  gen tok/s {Trend(list.Select(r => r.GenTps))}  wait p95 {Percentile(list.Select(r => r.WaitMs / 1000), 95):0.0} s"));
        }
        var cache = ok.Where(r => r.Cache is not null).GroupBy(r => r.Cache!).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        if (cache.Count > 0)
        {
            text.AppendLine("  cache     " + string.Join(", ", cache.Select(g =>
                Invariant($"{g.Key} {g.Count()} (prompt p50 {Percentile(g.Select(r => r.PromptMs), 50):0} ms)"))));
        }
        foreach (var error in failed.GroupBy(r => Short(r.Error)).OrderByDescending(g => g.Count()).Take(5))
        {
            text.AppendLine(Invariant($"  error x{error.Count()}: {error.Key}"));
        }
        if (Count(set, "kvError") > 0 || Count(set, "kvEvict") > 0)
        {
            text.AppendLine(Invariant($"  kv        errors {Count(set, "kvError")}, evictions {Of(set, "kvEvict").Sum(e => Field(e, "files")):0} files"));
        }

        var samples = set.Samples;
        if (samples.Count > 1)
        {
            text.AppendLine(Invariant($"Memory    first hour -> last hour (min / max over the period), {samples.Count} samples"));
            Drift(text, samples, s => s.HostPrivateMib, "host private MiB", "0.0");
            Drift(text, samples, s => s.GcHeapMib, "host GC heap MiB", "0.0");
            Drift(text, samples, s => s.HostHandles, "host handles", "0");
            Drift(text, samples, s => s.HostThreads, "host threads", "0");
            Drift(text, samples, s => s.EngineRamGib, "engine RAM GiB", "0.00");
            Drift(text, samples, s => s.VramUsedGib, "VRAM used GiB", "0.00");
            Drift(text, samples, s => s.RamUsedGib, "system RAM GiB", "0.00");
            Drift(text, samples, s => s.KvGib, "KV cache GiB", "0.00");
            var gaps = samples.Zip(samples.Skip(1), (a, b) => (a.At, Gap: b.At - a.At))
                .Where(g => g.Gap > sampleInterval * 3)
                .ToList();
            if (gaps.Count > 0)
            {
                var longest = gaps.MaxBy(g => g.Gap);
                text.AppendLine(Invariant($"Gaps      {gaps.Count} gaps over {(sampleInterval * 3).TotalMinutes:0} min without samples (sleep, hang or app closed); longest {longest.Gap.TotalMinutes:0} min at {longest.At:MM-dd HH:mm}"));
            }
            var states = samples.GroupBy(s => s.State).Select(g => Invariant($"{g.Key} {100.0 * g.Count() / samples.Count:0.0}%"));
            text.AppendLine($"States    {string.Join(", ", states)}");
        }
        return text.ToString().TrimEnd();
    }

    static void Drift(StringBuilder text, IReadOnlyList<SampleRecord> samples, Func<SampleRecord, double?> value, string label, string format)
    {
        var values = samples.Where(s => value(s) is not null).ToList();
        if (values.Count == 0)
        {
            return;
        }
        var start = values[0].At;
        var end = values[^1].At;
        var head = values.Where(s => s.At <= start.AddHours(1)).Average(s => value(s)!.Value);
        var tail = values.Where(s => s.At >= end.AddHours(-1)).Average(s => value(s)!.Value);
        var all = values.Select(s => value(s)!.Value).ToList();
        text.AppendLine(string.Format(CultureInfo.InvariantCulture, "  {0,-18} {1,9:" + format + "} -> {2,-9:" + format + "} ({3:" + format + "} / {4:" + format + "})",
            label, head, tail, all.Min(), all.Max()));
    }

    static string Trend(IEnumerable<double?> source)
    {
        var values = source.OfType<double>().ToList();
        if (values.Count == 0)
        {
            return "-";
        }
        var tenth = Math.Max(1, values.Count / 10);
        return Invariant($"{Percentile(values.Take(tenth), 50):0.0} -> {Percentile(values.TakeLast(tenth), 50):0.0}");
    }

    static string Label(RequestRecord request) =>
        request.Endpoint == "chat" && request.Stream ? "chat/stream" : request.Endpoint;

    static IEnumerable<EventRecord> Of(RecordSet set, string type) => set.Events.Where(e => e.Type == type);

    static int Count(RecordSet set, string type) => Of(set, type).Count();

    static JsonObject? Data(EventRecord e) => e.Data is null ? null : JsonNode.Parse(e.Data) as JsonObject;

    static double Field(EventRecord e, string key) =>
        Data(e)?[key] is JsonValue value && value.TryGetValue<double>(out var number) ? number : double.NaN;

    static double Percentile(IEnumerable<double?> source, int percent) => Percentile(source.OfType<double>(), percent);

    static double Percentile(IEnumerable<double> source, int percent)
    {
        var sorted = source.Where(v => !double.IsNaN(v)).Order().ToList();
        if (sorted.Count == 0)
        {
            return double.NaN;
        }
        var index = (int)Math.Ceiling(percent / 100.0 * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    static string Short(string? message) =>
        message is null ? "" : (message.Length > 120 ? message[..120] + "..." : message).ReplaceLineEndings(" ");

    static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
