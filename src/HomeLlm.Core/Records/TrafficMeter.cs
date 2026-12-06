namespace HomeLlm.Core.Records;

public sealed record TrafficSnapshot(double[] In, double[] Out, IReadOnlyList<RequestRecord> Recent, int? ContextTokens);

public sealed class TrafficMeter(Func<DateTimeOffset>? clock = null)
{
    public const int Seconds = 900;
    const int RecentLimit = 30;
    readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.UtcNow);
    readonly Lock gate = new();
    readonly double[] prompt = new double[Seconds];
    readonly double[] generated = new double[Seconds];
    readonly LinkedList<RequestRecord> recent = new();
    long head = -1;
    int? contextTokens;

    public void Generated(int tokens = 1)
    {
        var now = clock().ToUnixTimeMilliseconds();
        lock (gate)
        {
            Spread(generated, tokens, now, now);
        }
    }

    public void Generated(RequestRecord record, int totalTokens)
    {
        var delta = Math.Max(0, totalTokens - record.StreamedTokens);
        record.StreamedTokens += delta;
        Generated(delta);
    }

    public void Complete(RequestRecord record)
    {
        var end = clock().ToUnixTimeMilliseconds();
        var predicted = (long)(record.PredictedMs ?? 0);
        var promptMs = (long)(record.PromptMs ?? 0);
        var evaluated = Math.Max(0, (record.PromptTokens ?? 0) - (record.CachedTokens ?? 0));
        lock (gate)
        {
            Spread(prompt, evaluated, end - predicted - promptMs, end - predicted);
            Spread(generated, Math.Max(0, (record.CompletionTokens ?? 0) - record.StreamedTokens), end - predicted, end);
            recent.AddFirst(record);
            if (recent.Count > RecentLimit)
            {
                recent.RemoveLast();
            }
            if (record.PromptTokens is not null || record.CompletionTokens is not null)
            {
                contextTokens = (record.PromptTokens ?? 0) + (record.CompletionTokens ?? 0);
            }
        }
    }

    public TrafficSnapshot Snapshot()
    {
        var now = clock().ToUnixTimeMilliseconds();
        lock (gate)
        {
            Advance(now / 1000);
            var inSeries = new double[Seconds];
            var outSeries = new double[Seconds];
            for (var i = 0; i < Seconds; i++)
            {
                var index = Index(head - Seconds + 1 + i);
                inSeries[i] = Math.Round(prompt[index], 1);
                outSeries[i] = Math.Round(generated[index], 1);
            }
            return new TrafficSnapshot(inSeries, outSeries, [.. recent], contextTokens);
        }
    }

    void Spread(double[] series, int tokens, long fromMs, long toMs)
    {
        Advance(clock().ToUnixTimeMilliseconds() / 1000);
        if (tokens <= 0)
        {
            return;
        }
        if (toMs <= fromMs)
        {
            AddAt(series, toMs / 1000, tokens);
            return;
        }
        var span = (double)(toMs - fromMs);
        for (var second = fromMs / 1000; second <= (toMs - 1) / 1000; second++)
        {
            var overlap = Math.Min(toMs, (second + 1) * 1000) - Math.Max(fromMs, second * 1000);
            AddAt(series, second, tokens * overlap / span);
        }
    }

    void AddAt(double[] series, long second, double tokens)
    {
        if (second <= head && second > head - Seconds)
        {
            series[Index(second)] += tokens;
        }
    }

    void Advance(long second)
    {
        if (head < 0)
        {
            head = second;
            return;
        }
        for (var s = Math.Max(head + 1, second - Seconds + 1); s <= second; s++)
        {
            prompt[Index(s)] = 0;
            generated[Index(s)] = 0;
        }
        head = Math.Max(head, second);
    }

    static int Index(long second) => (int)(((second % Seconds) + Seconds) % Seconds);
}
