using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace HomeLlm.Core.Records;

public sealed class RecordStore : IAsyncDisposable
{
    static readonly Table Requests = new("requests", typeof(RequestRecord));
    static readonly Table Samples = new("samples", typeof(SampleRecord));
    static readonly Table Events = new("events", typeof(EventRecord));
    readonly Channel<object>? queue;
    readonly Task? writer;
    readonly string path;
    readonly int keepDays;

    public RecordStore(string path, int keepDays, bool enabled = true)
    {
        this.path = path;
        this.keepDays = keepDays;
        if (!enabled)
        {
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var connection = Open(path))
        {
            Execute(connection, "PRAGMA journal_mode=WAL;");
            foreach (var table in new[] { Requests, Samples, Events })
            {
                Execute(connection, table.CreateSql);
            }
        }
        queue = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
        writer = Task.Run(WriteLoopAsync);
    }

    public static RecordStore None { get; } = new("", 0, enabled: false);

    public bool Enabled => queue is not null;

    public void Event(string type, JsonObject? data = null) =>
        queue?.Writer.TryWrite(new EventRecord { Type = type, Data = data is { Count: > 0 } ? data.ToJsonString() : null });

    public void Request(RequestRecord record) => queue?.Writer.TryWrite(record);

    public void Sample(SampleRecord record) => queue?.Writer.TryWrite(record);

    public static RecordSet Read(string path, DateTimeOffset since)
    {
        if (!File.Exists(path))
        {
            return new RecordSet([], [], []);
        }
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        var from = since.ToUnixTimeMilliseconds();
        return new RecordSet(
            Events.Select<EventRecord>(connection, from),
            Requests.Select<RequestRecord>(connection, from),
            Samples.Select<SampleRecord>(connection, from));
    }

    public async ValueTask DisposeAsync()
    {
        if (queue is null || writer is null)
        {
            return;
        }
        queue.Writer.TryComplete();
        try
        {
            await writer;
        }
        catch (SqliteException)
        {
        }
    }

    static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 30,
        }.ToString());
        connection.Open();
        return connection;
    }

    static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    async Task WriteLoopAsync()
    {
        using var connection = Open(path);
        var pruned = DateTime.MinValue;
        var batch = new List<object>();
        while (await queue!.Reader.WaitToReadAsync())
        {
            while (batch.Count < 500 && queue.Reader.TryRead(out var item))
            {
                batch.Add(item);
            }
            try
            {
                using var transaction = connection.BeginTransaction();
                foreach (var item in batch)
                {
                    var table = item switch
                    {
                        RequestRecord => Requests,
                        SampleRecord => Samples,
                        _ => Events,
                    };
                    table.Insert(connection, transaction, item);
                }
                if (DateTime.UtcNow - pruned > TimeSpan.FromHours(1))
                {
                    var cutoff = DateTimeOffset.Now.AddDays(-keepDays).ToUnixTimeMilliseconds();
                    foreach (var table in new[] { Requests, Samples, Events })
                    {
                        table.Prune(connection, transaction, cutoff);
                    }
                    pruned = DateTime.UtcNow;
                }
                transaction.Commit();
            }
            catch (SqliteException)
            {
            }
            batch.Clear();
        }
    }

    sealed class Table
    {
        readonly string name;
        readonly PropertyInfo[] properties;
        readonly string insertSql;

        public Table(string name, Type type)
        {
            this.name = name;
            properties = type.GetProperties();
            var columns = properties.Select(p => Column(p.Name)).ToList();
            CreateSql = $"CREATE TABLE IF NOT EXISTS {name} (id INTEGER PRIMARY KEY, "
                + string.Join(", ", properties.Select(p => $"{Column(p.Name)} {SqlType(p.PropertyType)}"))
                + $"); CREATE INDEX IF NOT EXISTS {name}_at ON {name} (at);";
            insertSql = $"INSERT INTO {name} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", columns.Select(c => "$" + c))})";
        }

        public string CreateSql { get; }

        public void Insert(SqliteConnection connection, SqliteTransaction transaction, object item)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = insertSql;
            foreach (var property in properties)
            {
                command.Parameters.AddWithValue("$" + Column(property.Name), ToSql(property.GetValue(item)));
            }
            command.ExecuteNonQuery();
        }

        public void Prune(SqliteConnection connection, SqliteTransaction transaction, long cutoff)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {name} WHERE at < $cutoff";
            command.Parameters.AddWithValue("$cutoff", cutoff);
            command.ExecuteNonQuery();
        }

        public List<T> Select<T>(SqliteConnection connection, long from) where T : new()
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {string.Join(", ", properties.Select(p => Column(p.Name)))} FROM {name} WHERE at >= $from ORDER BY at, id";
            command.Parameters.AddWithValue("$from", from);
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read())
            {
                var row = new T();
                for (var i = 0; i < properties.Length; i++)
                {
                    if (!reader.IsDBNull(i))
                    {
                        properties[i].SetValue(row, FromSql(reader.GetValue(i), properties[i].PropertyType));
                    }
                }
                rows.Add(row);
            }
            return rows;
        }

        static string Column(string property) =>
            string.Concat(property.Select((c, i) => char.IsUpper(c) && i > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

        static string SqlType(Type type) => (Nullable.GetUnderlyingType(type) ?? type) switch
        {
            var t when t == typeof(string) => "TEXT",
            var t when t == typeof(double) => "REAL",
            _ => "INTEGER",
        };

        static object ToSql(object? value) => value switch
        {
            null => DBNull.Value,
            DateTimeOffset at => at.ToUnixTimeMilliseconds(),
            bool flag => flag ? 1 : 0,
            _ => value,
        };

        static object FromSql(object value, Type type)
        {
            var target = Nullable.GetUnderlyingType(type) ?? type;
            return target switch
            {
                _ when target == typeof(DateTimeOffset) => DateTimeOffset.FromUnixTimeMilliseconds((long)value).ToLocalTime(),
                _ when target == typeof(bool) => (long)value != 0,
                _ => Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture),
            };
        }
    }
}
