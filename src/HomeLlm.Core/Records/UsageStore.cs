using HomeLlm.Core.Config;
using Microsoft.Data.Sqlite;

namespace HomeLlm.Core.Records;

public sealed record TokenCost(decimal PromptCost, decimal CachedPromptCost, decimal CompletionCost, decimal CacheSavings)
{
    public decimal TotalCost => PromptCost + CachedPromptCost + CompletionCost;
}

public sealed record UsageEntry(
    DateTimeOffset At,
    string Model,
    string Endpoint,
    int PromptTokens,
    int CachedTokens,
    int CompletionTokens,
    TokenCost Cost);

public sealed record ModelUsageSummary(
    string Model,
    long Requests,
    long PromptTokens,
    long CachedTokens,
    long CompletionTokens,
    double PromptCost,
    double CachedPromptCost,
    double CompletionCost,
    double CacheSavings)
{
    public long UncachedTokens => Math.Max(0, PromptTokens - CachedTokens);
    public long TotalTokens => PromptTokens + CompletionTokens;
    public double TotalCost => Math.Round(PromptCost + CachedPromptCost + CompletionCost, 10);
    public double CacheHitRatio => PromptTokens > 0 ? Math.Round(CachedTokens / (double)PromptTokens, 4) : 0;
}

public sealed record UsageSummary(
    long Requests,
    long PromptTokens,
    long CachedTokens,
    long CompletionTokens,
    double PromptCost,
    double CachedPromptCost,
    double CompletionCost,
    double CacheSavings,
    double UsageDaily,
    double UsageWeekly,
    double UsageMonthly,
    IReadOnlyList<ModelUsageSummary> Models)
{
    public long UncachedTokens => Math.Max(0, PromptTokens - CachedTokens);
    public long TotalTokens => PromptTokens + CompletionTokens;
    public double TotalCost => Math.Round(PromptCost + CachedPromptCost + CompletionCost, 10);
    public double CacheHitRatio => PromptTokens > 0 ? Math.Round(CachedTokens / (double)PromptTokens, 4) : 0;
}

public sealed record UsagePeriods(UsageSummary Today, UsageSummary Week, UsageSummary Month);

public sealed class UsageStore : IDisposable
{
    const string CreateSql = """
        CREATE TABLE IF NOT EXISTS usage (
            id INTEGER PRIMARY KEY,
            at INTEGER NOT NULL,
            model TEXT NOT NULL,
            endpoint TEXT NOT NULL,
            prompt_tokens INTEGER NOT NULL,
            cached_tokens INTEGER NOT NULL,
            completion_tokens INTEGER NOT NULL,
            prompt_cost REAL NOT NULL,
            cached_prompt_cost REAL NOT NULL,
            completion_cost REAL NOT NULL,
            cache_savings REAL NOT NULL
        );
        CREATE INDEX IF NOT EXISTS usage_at ON usage (at);
        CREATE INDEX IF NOT EXISTS usage_model_at ON usage (model, at);
        """;

    const string InsertSql = """
        INSERT INTO usage (
            at, model, endpoint,
            prompt_tokens, cached_tokens, completion_tokens,
            prompt_cost, cached_prompt_cost, completion_cost, cache_savings
        ) VALUES (
            $at, $model, $endpoint,
            $prompt_tokens, $cached_tokens, $completion_tokens,
            $prompt_cost, $cached_prompt_cost, $completion_cost, $cache_savings
        )
        """;

    readonly Lock gate = new();
    readonly SqliteConnection connection;
    bool disposed;

    public UsageStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 30,
        }.ToString());
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        pragma.ExecuteNonQuery();
        using var create = connection.CreateCommand();
        create.CommandText = CreateSql;
        create.ExecuteNonQuery();
    }

    public static TokenCost CalculateCost(ModelPricing pricing, int promptTokens, int cachedTokens, int completionTokens)
    {
        var prompt = Math.Max(0, promptTokens);
        var cached = Math.Clamp(cachedTokens, 0, prompt);
        var uncached = prompt - cached;
        var completion = Math.Max(0, completionTokens);
        var promptRate = pricing.PromptPerToken;
        var cachedRate = pricing.CachedPromptPerToken;
        var completionRate = pricing.CompletionPerToken;
        return new TokenCost(
            uncached * promptRate,
            cached * cachedRate,
            completion * completionRate,
            cached * Math.Max(0m, promptRate - cachedRate));
    }

    public void Record(UsageEntry entry)
    {
        var prompt = Math.Max(0, entry.PromptTokens);
        var cached = Math.Clamp(entry.CachedTokens, 0, prompt);
        var completion = Math.Max(0, entry.CompletionTokens);
        lock (gate)
        {
            if (disposed)
            {
                return;
            }
            using var command = connection.CreateCommand();
            command.CommandText = InsertSql;
            command.Parameters.AddWithValue("$at", entry.At.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$model", entry.Model);
            command.Parameters.AddWithValue("$endpoint", entry.Endpoint);
            command.Parameters.AddWithValue("$prompt_tokens", prompt);
            command.Parameters.AddWithValue("$cached_tokens", cached);
            command.Parameters.AddWithValue("$completion_tokens", completion);
            command.Parameters.AddWithValue("$prompt_cost", (double)entry.Cost.PromptCost);
            command.Parameters.AddWithValue("$cached_prompt_cost", (double)entry.Cost.CachedPromptCost);
            command.Parameters.AddWithValue("$completion_cost", (double)entry.Cost.CompletionCost);
            command.Parameters.AddWithValue("$cache_savings", (double)entry.Cost.CacheSavings);
            command.ExecuteNonQuery();
        }
    }

    public UsagePeriods SummarizePeriods(DateTimeOffset? now = null, TimeZoneInfo? timeZone = null)
    {
        var instant = now ?? DateTimeOffset.UtcNow;
        var zone = timeZone ?? TimeZoneInfo.Local;
        var day = TimeZoneInfo.ConvertTime(instant, zone).Date;
        var week = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        var month = new DateTime(day.Year, day.Month, 1);
        UsageSummary Since(DateTime start) => Summarize(
            startTimeSeconds: new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(start, zone)).ToUnixTimeSeconds(),
            now: instant);
        return new UsagePeriods(Since(day), Since(week), Since(month));
    }

    public UsageSummary Summarize(
        long? startTimeSeconds = null,
        long? endTimeSeconds = null,
        string? modelFilter = null,
        DateTimeOffset? now = null)
    {
        var utc = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var dayStart = new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
        var daysSinceMonday = ((int)utc.DayOfWeek + 6) % 7;
        var weekStart = dayStart.AddDays(-daysSinceMonday);
        var monthStart = new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);

        lock (gate)
        {
            if (disposed)
            {
                return new UsageSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []);
            }

            var models = QueryByModel(startTimeSeconds, endTimeSeconds, modelFilter);
            var daily = QueryCostSince(dayStart.ToUnixTimeMilliseconds(), modelFilter);
            var weekly = QueryCostSince(weekStart.ToUnixTimeMilliseconds(), modelFilter);
            var monthly = QueryCostSince(monthStart.ToUnixTimeMilliseconds(), modelFilter);

            long requests = 0;
            long promptTokens = 0;
            long cachedTokens = 0;
            long completionTokens = 0;
            double promptCost = 0;
            double cachedPromptCost = 0;
            double completionCost = 0;
            double cacheSavings = 0;

            foreach (var item in models)
            {
                requests += item.Requests;
                promptTokens += item.PromptTokens;
                cachedTokens += item.CachedTokens;
                completionTokens += item.CompletionTokens;
                promptCost += item.PromptCost;
                cachedPromptCost += item.CachedPromptCost;
                completionCost += item.CompletionCost;
                cacheSavings += item.CacheSavings;
            }

            return new UsageSummary(
                requests,
                promptTokens,
                cachedTokens,
                completionTokens,
                Math.Round(promptCost, 10),
                Math.Round(cachedPromptCost, 10),
                Math.Round(completionCost, 10),
                Math.Round(cacheSavings, 10),
                Math.Round(daily, 10),
                Math.Round(weekly, 10),
                Math.Round(monthly, 10),
                models);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            connection.Dispose();
        }
    }

    List<ModelUsageSummary> QueryByModel(long? startTimeSeconds, long? endTimeSeconds, string? modelFilter)
    {
        using var command = connection.CreateCommand();
        var conditions = new List<string>();
        if (startTimeSeconds is { } start)
        {
            conditions.Add("at >= $start");
            command.Parameters.AddWithValue("$start", start * 1000L);
        }
        if (endTimeSeconds is { } end)
        {
            conditions.Add("at < $end");
            command.Parameters.AddWithValue("$end", end * 1000L);
        }
        AddModelFilter(conditions, command, modelFilter);

        var where = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";
        command.CommandText = $"""
            SELECT
                model,
                COUNT(*),
                COALESCE(SUM(prompt_tokens), 0),
                COALESCE(SUM(cached_tokens), 0),
                COALESCE(SUM(completion_tokens), 0),
                COALESCE(SUM(prompt_cost), 0),
                COALESCE(SUM(cached_prompt_cost), 0),
                COALESCE(SUM(completion_cost), 0),
                COALESCE(SUM(cache_savings), 0)
            FROM usage
            {where}
            GROUP BY model
            ORDER BY model
            """;

        var rows = new List<ModelUsageSummary>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new ModelUsageSummary(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                Math.Round(reader.GetDouble(5), 10),
                Math.Round(reader.GetDouble(6), 10),
                Math.Round(reader.GetDouble(7), 10),
                Math.Round(reader.GetDouble(8), 10)));
        }
        return rows;
    }

    double QueryCostSince(long fromMs, string? modelFilter)
    {
        using var command = connection.CreateCommand();
        var conditions = new List<string> { "at >= $from" };
        command.Parameters.AddWithValue("$from", fromMs);
        AddModelFilter(conditions, command, modelFilter);
        command.CommandText = $"""
            SELECT COALESCE(SUM(prompt_cost + cached_prompt_cost + completion_cost), 0)
            FROM usage
            WHERE {string.Join(" AND ", conditions)}
            """;
        var result = command.ExecuteScalar();
        return result is null or DBNull ? 0 : Convert.ToDouble(result);
    }

    static void AddModelFilter(List<string> conditions, SqliteCommand command, string? modelFilter)
    {
        if (string.IsNullOrWhiteSpace(modelFilter))
        {
            return;
        }
        var prefix = modelFilter + "/";
        conditions.Add("(model = $model OR substr(model, 1, $prefix_len) = $prefix)");
        command.Parameters.AddWithValue("$model", modelFilter);
        command.Parameters.AddWithValue("$prefix_len", prefix.Length);
        command.Parameters.AddWithValue("$prefix", prefix);
    }
}
