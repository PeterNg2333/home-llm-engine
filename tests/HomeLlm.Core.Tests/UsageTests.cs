using HomeLlm.Core.Config;
using HomeLlm.Core.Records;

namespace HomeLlm.Core.Tests;

public sealed class UsageTests
{
    [Fact]
    public void CalculatesRelativeCloudCostWithCachedDiscountAndSavings()
    {
        var pricing = new ModelPricing
        {
            PromptUsdPerMillion = 0.05m,
            CompletionUsdPerMillion = 0.30m,
            CachedPromptUsdPerMillion = 0.01m,
        };

        var cost = UsageStore.CalculateCost(pricing, promptTokens: 10_000, cachedTokens: 8_000, completionTokens: 1_000);

        Assert.Equal(0.0001m, cost.PromptCost);
        Assert.Equal(0.00008m, cost.CachedPromptCost);
        Assert.Equal(0.0003m, cost.CompletionCost);
        Assert.Equal(0.00048m, cost.TotalCost);
        Assert.Equal(0.00032m, cost.CacheSavings);
    }

    [Fact]
    public void ClampsCachedTokensToPromptTokens()
    {
        var pricing = new ModelPricing
        {
            PromptUsdPerMillion = 0.10m,
            CompletionUsdPerMillion = 0.20m,
            CachedPromptUsdPerMillion = 0.02m,
        };

        var cost = UsageStore.CalculateCost(pricing, promptTokens: 1_000, cachedTokens: 5_000, completionTokens: 500);

        Assert.Equal(0m, cost.PromptCost);
        Assert.Equal(0.00002m, cost.CachedPromptCost);
        Assert.Equal(0.0001m, cost.CompletionCost);
        Assert.Equal(0.00008m, cost.CacheSavings);
    }

    [Fact]
    public void PersistsAcrossRestartsAndAggregatesByModelAndTimeWindow()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "usage.db");
        var qwen = new ModelPricing { PromptUsdPerMillion = 0.05m, CompletionUsdPerMillion = 0.30m, CachedPromptUsdPerMillion = 0.01m };
        var gemma = new ModelPricing { PromptUsdPerMillion = 0.05m, CompletionUsdPerMillion = 0.15m, CachedPromptUsdPerMillion = 0.0125m };
        var now = new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero);

        using (var first = new UsageStore(path))
        {
            first.Record(new UsageEntry(now.AddDays(-20), "qwen4-35b-a3b/28k", "chat", 10_000, 0, 1_000, UsageStore.CalculateCost(qwen, 10_000, 0, 1_000)));
            first.Record(new UsageEntry(now.AddDays(-2), "qwen4-35b-a3b/vision-28k", "chat", 10_000, 8_000, 1_000, UsageStore.CalculateCost(qwen, 10_000, 8_000, 1_000)));
            first.Record(new UsageEntry(now.AddHours(-1), "gemma4-12b/vision-16k", "call", 20_000, 10_000, 2_000, UsageStore.CalculateCost(gemma, 20_000, 10_000, 2_000)));
        }

        using var second = new UsageStore(path);
        var all = second.Summarize(now: now);
        Assert.Equal(3, all.Requests);
        Assert.Equal(40_000, all.PromptTokens);
        Assert.Equal(18_000, all.CachedTokens);
        Assert.Equal(22_000, all.UncachedTokens);
        Assert.Equal(4_000, all.CompletionTokens);
        Assert.Equal(44_000, all.TotalTokens);
        Assert.Equal(3, all.Models.Count);
        Assert.Equal(0.000925, all.UsageDaily);
        Assert.Equal(0.001405, all.UsageWeekly);
        Assert.Equal(0.001405, all.UsageMonthly);
        Assert.Equal(0.002205, all.TotalCost);

        var qwenOnly = second.Summarize(modelFilter: "qwen4-35b-a3b", now: now);
        Assert.Equal(2, qwenOnly.Requests);
        Assert.Equal(2, qwenOnly.Models.Count);
        Assert.Equal(0.00128, qwenOnly.TotalCost);

        var recent = second.Summarize(startTimeSeconds: now.AddDays(-3).ToUnixTimeSeconds(), endTimeSeconds: now.ToUnixTimeSeconds(), now: now);
        Assert.Equal(2, recent.Requests);
        Assert.Equal(0.001405, recent.TotalCost);
    }

    [Fact]
    public void PanelPeriodsCombineModelsUsingLocalCalendarBoundaries()
    {
        using var temp = new TempDirectory();
        using var store = new UsageStore(Path.Combine(temp.Path, "usage.db"));
        var zone = TimeZoneInfo.CreateCustomTimeZone("Panel", TimeSpan.FromHours(8), "Panel", "Panel");
        var now = new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.FromHours(8));
        var midnight = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.FromHours(8));
        var pricing = new ModelPricing { PromptUsdPerMillion = 1m, CompletionUsdPerMillion = 2m, CachedPromptUsdPerMillion = 0.1m };
        foreach (var (at, model) in new[]
        {
            (midnight.AddSeconds(-1), "qwen/28k"),
            (midnight, "gemma/16k"),
            (now, "qwen/28k"),
            (new DateTimeOffset(2026, 12, 7, 0, 0, 0, now.Offset), "gemma/16k"),
            (new DateTimeOffset(2026, 12, 6, 23, 59, 59, now.Offset), "qwen/28k"),
            (new DateTimeOffset(2026, 12, 1, 0, 0, 0, now.Offset), "gemma/16k"),
            (new DateTimeOffset(2026, 11, 30, 23, 59, 59, now.Offset), "qwen/28k"),
        })
        {
            store.Record(new UsageEntry(at, model, "chat", 1000, 500, 100, UsageStore.CalculateCost(pricing, 1000, 500, 100)));
        }

        var periods = store.SummarizePeriods(now, zone);

        Assert.Equal(2, periods.Today.Requests);
        Assert.Equal(4, periods.Week.Requests);
        Assert.Equal(6, periods.Month.Requests);
        Assert.Equal(2000, periods.Today.PromptTokens);
        Assert.Equal(1000, periods.Today.CachedTokens);
        Assert.Equal(200, periods.Today.CompletionTokens);
        Assert.Equal(0.0015, periods.Today.TotalCost);
        Assert.Equal(0.0009, periods.Today.CacheSavings);
        Assert.Equal(2, periods.Today.Models.Count);
    }

    [Fact]
    public void PanelWeekCanIncludeThePreviousMonth()
    {
        using var temp = new TempDirectory();
        using var store = new UsageStore(Path.Combine(temp.Path, "usage.db"));
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        store.Record(new UsageEntry(now.AddDays(-1), "qwen/28k", "chat", 10, 0, 5, new TokenCost(1, 0, 0, 0)));

        var periods = store.SummarizePeriods(now, TimeZoneInfo.Utc);

        Assert.Equal(0, periods.Today.Requests);
        Assert.Equal(1, periods.Week.Requests);
        Assert.Equal(0, periods.Month.Requests);
    }

    [Fact]
    public void FormatsPerTokenPricingWithoutScientificNotation()
    {
        var pricing = new ModelPricing
        {
            PromptUsdPerMillion = 0.05m,
            CompletionUsdPerMillion = 0.30m,
            CachedPromptUsdPerMillion = 0.0125m,
        };

        Assert.Equal("0.00000005", ModelPricing.FormatPerToken(pricing.PromptPerToken));
        Assert.Equal("0.0000003", ModelPricing.FormatPerToken(pricing.CompletionPerToken));
        Assert.Equal("0.0000000125", ModelPricing.FormatPerToken(pricing.CachedPromptPerToken));
        Assert.Equal("0", ModelPricing.FormatPerToken(0m));
    }
}
