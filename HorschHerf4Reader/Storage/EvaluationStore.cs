using System.Globalization;
using System.IO;
using System.Text.Json;
using HorschHerf4Reader.Herf4;
using Microsoft.Data.Sqlite;

namespace HorschHerf4Reader.Storage;

/// <summary>Row in the list of saved evaluations.</summary>
public sealed record EvaluationSummary(
    long Id, string Name, string Comment, DateTime CreatedAt, string CreatedBy, string FileNames, int FileCount);

/// <summary>What was visible when the evaluation was saved, so it opens the same way.</summary>
public sealed record ViewState(List<string> HiddenChannels, double? PinnedTime);

public sealed record LoadedEvaluation(EvaluationSummary Summary, List<Herf4File> Files, ViewState View);

/// <summary>
/// Saved evaluations in a single SQLite file. The full measurement data is stored (samples as BLOB),
/// so the database is self-contained and can be handed to a colleague without the .herf4 files.
/// Per-channel statistics are stored as well, so the database can also be queried directly with SQL.
/// </summary>
public sealed class EvaluationStore
{
    private const int SchemaVersion = 1;

    public string DatabasePath { get; }

    public EvaluationStore(string databasePath)
    {
        DatabasePath = databasePath;
        EnsureSchema();
    }

    private SqliteConnection Open()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,          // don't keep the file open → it can be copied / moved / switched freely
            DefaultTimeout = 10,      // wait up to 10 s if a colleague is writing at the same moment
        }.ToString();
        var con = new SqliteConnection(cs);
        con.Open();
        Exec(con, "PRAGMA foreign_keys = ON;");
        return con;
    }

    private void EnsureSchema()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!);
        using var con = Open();

        long version = (long)Scalar(con, "PRAGMA user_version;")!;
        if (version > SchemaVersion)
            throw new InvalidOperationException(
                $"The database was created by a newer version of herf4 Reader (schema {version}). Please update the program.");

        // a non-empty database without our tables is someone else's file – don't touch it
        if (version == 0 && (long)Scalar(con, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table';")! > 0
                         && (long)Scalar(con, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'Evaluations';")! == 0)
            throw new InvalidOperationException("This SQLite file is not a herf4 Reader evaluation database.");

        // journal_mode stays at the default (DELETE): WAL does not work on network shares
        Exec(con, """
            CREATE TABLE IF NOT EXISTS Evaluations (
                Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                Name        TEXT    NOT NULL,
                Comment     TEXT    NOT NULL DEFAULT '',
                CreatedAt   TEXT    NOT NULL,              -- ISO 8601, local time
                CreatedBy   TEXT    NOT NULL,
                ViewState   TEXT                           -- JSON: hidden channels, pinned time
            );
            CREATE TABLE IF NOT EXISTS Measurements (
                Id           INTEGER PRIMARY KEY AUTOINCREMENT,
                EvaluationId INTEGER NOT NULL REFERENCES Evaluations(Id) ON DELETE CASCADE,
                Position     INTEGER NOT NULL,
                FileName     TEXT    NOT NULL,
                SourcePath   TEXT    NOT NULL,             -- where the .herf4 file was when it was saved
                InfoText     TEXT    NOT NULL,
                RateMs       INTEGER NOT NULL,
                SampleCount  INTEGER NOT NULL,
                StartedAt    TEXT,                         -- ISO 8601, local time
                Device       TEXT    NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS Channels (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                MeasurementId INTEGER NOT NULL REFERENCES Measurements(Id) ON DELETE CASCADE,
                Position      INTEGER NOT NULL,
                Letter        TEXT    NOT NULL,
                Name          TEXT    NOT NULL,
                Unit          TEXT    NOT NULL,
                RangeMin      REAL    NOT NULL,
                RangeMax      REAL    NOT NULL,
                Min           REAL,
                Mean          REAL,
                Max           REAL,
                StdDev        REAL,
                Samples       BLOB    NOT NULL             -- SampleCount × float64, little-endian
            );
            CREATE INDEX IF NOT EXISTS IX_Measurements_Evaluation ON Measurements(EvaluationId);
            CREATE INDEX IF NOT EXISTS IX_Channels_Measurement ON Channels(MeasurementId);
            """);
        Exec(con, $"PRAGMA user_version = {SchemaVersion};");
    }

    public long Save(string name, string comment, IReadOnlyList<Herf4File> files, ViewState view)
    {
        using var con = Open();
        using var tx = con.BeginTransaction();

        long evalId = Insert(con, tx, """
            INSERT INTO Evaluations (Name, Comment, CreatedAt, CreatedBy, ViewState)
            VALUES ($name, $comment, $createdAt, $createdBy, $view);
            """,
            ("$name", name), ("$comment", comment),
            ("$createdAt", DateTime.Now.ToString("s", CultureInfo.InvariantCulture)),
            ("$createdBy", Environment.UserName),
            ("$view", JsonSerializer.Serialize(view)));

        for (int fi = 0; fi < files.Count; fi++)
        {
            var f = files[fi];
            long measId = Insert(con, tx, """
                INSERT INTO Measurements (EvaluationId, Position, FileName, SourcePath, InfoText, RateMs, SampleCount, StartedAt, Device)
                VALUES ($eval, $pos, $fileName, $source, $info, $rate, $count, $start, $device);
                """,
                ("$eval", evalId), ("$pos", fi), ("$fileName", f.FileName), ("$source", f.FilePath),
                ("$info", f.InfoText), ("$rate", f.RateMs), ("$count", f.SampleCount),
                ("$start", f.Start?.ToString("s", CultureInfo.InvariantCulture)), ("$device", f.Device));

            for (int ci = 0; ci < f.Channels.Count; ci++)
            {
                var c = f.Channels[ci];
                Insert(con, tx, """
                    INSERT INTO Channels (MeasurementId, Position, Letter, Name, Unit, RangeMin, RangeMax, Min, Mean, Max, StdDev, Samples)
                    VALUES ($meas, $pos, $letter, $name, $unit, $rmin, $rmax, $min, $mean, $max, $std, $samples);
                    """,
                    ("$meas", measId), ("$pos", ci), ("$letter", c.Letter), ("$name", c.Name), ("$unit", c.Unit),
                    ("$rmin", c.RangeMin), ("$rmax", c.RangeMax), ("$min", DbNum(c.Min)), ("$mean", DbNum(c.Mean)),
                    ("$max", DbNum(c.Max)), ("$std", DbNum(c.StdDev)), ("$samples", ToBlob(c.Values)));
            }
        }

        tx.Commit();
        return evalId;
    }

    public List<EvaluationSummary> List()
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT e.Id, e.Name, e.Comment, e.CreatedAt, e.CreatedBy,
                   COALESCE((SELECT group_concat(FileName, ', ') FROM
                             (SELECT FileName FROM Measurements m WHERE m.EvaluationId = e.Id ORDER BY m.Position)), ''),
                   (SELECT COUNT(*) FROM Measurements m WHERE m.EvaluationId = e.Id)
            FROM Evaluations e
            ORDER BY e.CreatedAt DESC, e.Id DESC;
            """;
        var list = new List<EvaluationSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadSummary(r));
        return list;
    }

    public LoadedEvaluation Load(long id)
    {
        using var con = Open();

        EvaluationSummary summary;
        ViewState view;
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT Id, Name, Comment, CreatedAt, CreatedBy,
                       (SELECT group_concat(FileName, ', ') FROM Measurements WHERE EvaluationId = $id),
                       (SELECT COUNT(*) FROM Measurements WHERE EvaluationId = $id),
                       ViewState
                FROM Evaluations WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) throw new InvalidOperationException("The evaluation no longer exists in the database.");
            summary = ReadSummary(r);
            view = (r.IsDBNull(7) ? null : JsonSerializer.Deserialize<ViewState>(r.GetString(7))) ?? new ViewState([], null);
        }

        var files = new List<Herf4File>();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = """
                SELECT Id, SourcePath, InfoText, RateMs, SampleCount, StartedAt, Device
                FROM Measurements WHERE EvaluationId = $id ORDER BY Position;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long measId = r.GetInt64(0);
                DateTime? start = r.IsDBNull(5) ? null : DateTime.Parse(r.GetString(5), CultureInfo.InvariantCulture);
                files.Add(Herf4File.FromStored(r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4),
                    start, r.GetString(6), LoadChannels(con, measId)));
            }
        }
        return new LoadedEvaluation(summary, files, view);
    }

    public void Delete(long id)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "DELETE FROM Evaluations WHERE Id = $id;";   // measurements + channels cascade
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // ---------------------------------------------------------------- helpers

    private static List<Herf4Channel> LoadChannels(SqliteConnection con, long measurementId)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT Letter, Name, Unit, RangeMin, RangeMax, Samples
            FROM Channels WHERE MeasurementId = $id ORDER BY Position;
            """;
        cmd.Parameters.AddWithValue("$id", measurementId);
        var channels = new List<Herf4Channel>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            channels.Add(new Herf4Channel
            {
                Letter = r.GetString(0),
                Name = r.GetString(1),
                Unit = r.GetString(2),
                RangeMin = r.GetDouble(3),
                RangeMax = r.GetDouble(4),
                Values = FromBlob((byte[])r.GetValue(5)),
            });
        }
        return channels;
    }

    private static EvaluationSummary ReadSummary(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetString(2),
        DateTime.Parse(r.GetString(3), CultureInfo.InvariantCulture), r.GetString(4),
        r.IsDBNull(5) ? "" : r.GetString(5), r.GetInt32(6));

    private static byte[] ToBlob(double[] values)
    {
        var bytes = new byte[values.Length * sizeof(double)];
        for (int i = 0; i < values.Length; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * sizeof(double)), values[i]);   // little-endian on Windows
        return bytes;
    }

    private static double[] FromBlob(byte[] bytes)
    {
        var values = new double[bytes.Length / sizeof(double)];
        for (int i = 0; i < values.Length; i++) values[i] = BitConverter.ToDouble(bytes, i * sizeof(double));
        return values;
    }

    private static object DbNum(double v) => double.IsFinite(v) ? v : DBNull.Value;

    private static void Exec(SqliteConnection con, string sql)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection con, string sql)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static long Insert(SqliteConnection con, SqliteTransaction tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql + " SELECT last_insert_rowid();";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }
}
