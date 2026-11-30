using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Yadbc.Host.Connections;

namespace Yadbc.Host.Dump;

public sealed class DumpException(string message) : Exception(message);

/// <summary>A pg_dump on this machine.</summary>
public sealed record PgDumpTool(string Path, string Version, int Major, int Minor);

/// <param name="Schema">One schema, or null for the whole database.</param>
/// <param name="Format">"plain" (an .sql script) or "custom" (an archive for pg_restore).</param>
/// <param name="Content">"all", "schema" (definitions only) or "data" (rows only).</param>
/// <param name="PgDump">An explicit pg_dump to use instead of the one found.</param>
public sealed record DumpRequest(string ConnectionId, string? Schema, string Format, string Content, string Path, string? PgDump = null);

public sealed record DumpStatus(
    string Id, string State, string Path, string? Current, int Tables, long Bytes, long ElapsedMs, string? Error);

/// <summary>
/// Database and schema dumps with the user's own pg_dump (yadbc doesn't ship one): found on PATH or in
/// the usual install folders, newest version first, since pg_dump refuses servers newer than itself.
/// It connects the way yadbc does (through the connection's tunnel, with its saved or shared login),
/// the password goes in the environment, never on the command line. Each dump is a job the UI polls;
/// cancelling or failing deletes the half-written file.
/// </summary>
public sealed partial class Dumps(ConnectionStore store, DataSourceCache sources, ILogger<Dumps> log) : IDisposable
{
    readonly ConcurrentDictionary<string, Job> _jobs = new();

    [GeneratedRegex(@"\)\s+(\d+)(?:\.(\d+))?")]
    private static partial Regex VersionPattern();

    public const string NotFound =
        "pg_dump wasn't found. Install the PostgreSQL client tools (the newest version dumps older servers too), " +
        "or point yadbc at a pg_dump you have. pgAdmin comes with one.";

    public static string NotAPgDump(string path) => $"{path} isn't a pg_dump that runs (pick the pg_dump{(OperatingSystem.IsWindows() ? ".exe" : "")} file).";

    /// <summary>The newest pg_dump found (or the explicit one), null when there's none.</summary>
    public static PgDumpTool? Find(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return Probe(explicitPath.Trim().Trim('"'));
        if (Environment.GetEnvironmentVariable("YADBC_PG_DUMP") is { Length: > 0 } env) return Probe(env);
        return Candidates().Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).Select(Probe).OfType<PgDumpTool>()
            .OrderByDescending(t => t.Major).ThenByDescending(t => t.Minor).FirstOrDefault();
    }

    static IEnumerable<string> Candidates()
    {
        var exe = OperatingSystem.IsWindows() ? "pg_dump.exe" : "pg_dump";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return System.IO.Path.Combine(dir.Trim('"'), exe);

        IEnumerable<string> Subdirs(string dir) => Directory.Exists(dir) ? Directory.GetDirectories(dir) : [];

        if (OperatingSystem.IsWindows())
        {
            string[] roots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            ];
            foreach (var root in roots.Where(r => r.Length > 0))
            {
                // EDB installer: PostgreSQL\17\bin. pgAdmin: pgAdmin 4\runtime (older: pgAdmin 4\v6\runtime).
                foreach (var v in Subdirs(System.IO.Path.Combine(root, "PostgreSQL"))) yield return System.IO.Path.Combine(v, "bin", exe);
                var pgAdmin = System.IO.Path.Combine(root, "pgAdmin 4");
                yield return System.IO.Path.Combine(pgAdmin, "runtime", exe);
                foreach (var v in Subdirs(pgAdmin)) yield return System.IO.Path.Combine(v, "runtime", exe);
            }
        }
        else
        {
            // Debian/Ubuntu keep every version side by side; PATH has only the default one.
            foreach (var v in Subdirs("/usr/lib/postgresql")) yield return System.IO.Path.Combine(v, "bin", exe);
            foreach (var v in Directory.Exists("/usr") ? Directory.GetDirectories("/usr", "pgsql-*") : []) yield return System.IO.Path.Combine(v, "bin", exe);
            // macOS: apps started from Finder don't get the shell's PATH, so Homebrew and Postgres.app are looked up.
            foreach (var brew in new[] { "/opt/homebrew", "/usr/local" })
            {
                yield return $"{brew}/bin/{exe}";
                yield return $"{brew}/opt/libpq/bin/{exe}";
                foreach (var v in Directory.Exists($"{brew}/opt") ? Directory.GetDirectories($"{brew}/opt", "postgresql@*") : [])
                    yield return System.IO.Path.Combine(v, "bin", exe);
            }
            foreach (var v in Subdirs("/Applications/Postgres.app/Contents/Versions")) yield return System.IO.Path.Combine(v, "bin", exe);
        }
    }

    /// <summary>`pg_dump --version` → "pg_dump (PostgreSQL) 17.2"; null when it isn't a pg_dump that runs.</summary>
    static PgDumpTool? Probe(string path)
    {
        // Only a file named pg_dump is ever started: a typed path to anything else (notepad.exe) would run it.
        if (!System.IO.Path.GetFileNameWithoutExtension(path).Equals("pg_dump", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            return null;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(path, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(5000))
            {
                p.Kill(entireProcessTree: true);
                return null;
            }
            var output = read.Result.Trim();
            if (p.ExitCode != 0) return null;
            var m = VersionPattern().Match(output);
            if (!output.StartsWith("pg_dump", StringComparison.Ordinal) || !m.Success) return null;
            var major = int.Parse(m.Groups[1].Value);
            var minor = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
            return new PgDumpTool(path, $"{major}.{minor}", major, minor);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>A file name to start from: database[-schema]-yyyyMMdd-HHmm.sql / .dump.</summary>
    public string SuggestedName(string connectionId, string? schema, string format)
    {
        var profile = store.Get(connectionId) ?? throw new DumpException("Unknown connection.");
        var name = string.Join('-', new[] { profile.Database, schema }.Where(s => !string.IsNullOrEmpty(s)));
        name = string.Concat(name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return $"{name}-{DateTime.Now:yyyyMMdd-HHmm}{(format == "custom" ? ".dump" : ".sql")}";
    }

    public async Task<DumpStatus> StartAsync(DumpRequest req, CancellationToken ct)
    {
        var profile = store.Get(req.ConnectionId) ?? throw new DumpException("Unknown connection.");
        if (req.Format is not ("plain" or "custom")) throw new DumpException("Format is plain or custom.");
        if (req.Content is not ("all" or "schema" or "data")) throw new DumpException("Content is all, schema or data.");
        var path = (req.Path ?? "").Trim().Trim('"');
        if (path.Length == 0 || !System.IO.Path.IsPathFullyQualified(path))
            throw new DumpException("Choose where to save the dump (a full path).");
        // A folder: the suggested name inside it. No extension: the format's (a bare "dump" is a file nobody recognises).
        if (Directory.Exists(path)) path = System.IO.Path.Combine(path, SuggestedName(req.ConnectionId, req.Schema, req.Format));
        else if (!System.IO.Path.HasExtension(path)) path += req.Format == "custom" ? ".dump" : ".sql";
        var folder = System.IO.Path.GetDirectoryName(path);
        if (folder is null || !Directory.Exists(folder)) throw new DumpException($"The folder {folder} doesn't exist.");
        if (_jobs.Values.Any(j => j.Running && string.Equals(j.Path, path, StringComparison.OrdinalIgnoreCase)))
            throw new DumpException("A dump into that file is already running.");

        var tool = Find(req.PgDump) ?? throw new DumpException(string.IsNullOrWhiteSpace(req.PgDump) ? NotFound : NotAPgDump(req.PgDump));
        int serverMajor;
        await using (var conn = await sources.OpenCatalogAsync(profile.Id, ct)) serverMajor = conn.PostgreSqlVersion.Major;
        if (tool.Major < serverMajor)
            throw new DumpException($"pg_dump {tool.Version} can't dump a PostgreSQL {serverMajor} server: it needs pg_dump {serverMajor} or newer ({tool.Path}).");

        var (host, port, password) = await sources.ClientEndpointAsync(profile.Id, ct);
        var psi = new ProcessStartInfo(tool.Path)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        string[] args =
        [
            "--host", host, "--port", port.ToString(), "--username", profile.Username, "--dbname", profile.Database,
            "--file", path, "--format", req.Format == "custom" ? "custom" : "plain",
            "--no-password", // never sit waiting for a prompt nobody sees
            "--verbose", // one stderr line per object: the progress the UI shows
        ];
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (req.Content == "schema") psi.ArgumentList.Add("--schema-only");
        if (req.Content == "data") psi.ArgumentList.Add("--data-only");
        // A pattern: quoted, so a mixed-case or odd name matches itself exactly.
        if (!string.IsNullOrEmpty(req.Schema)) psi.ArgumentList.Add($"--schema=\"{req.Schema.Replace("\"", "\"\"")}\"");
        if (password is not null) psi.Environment["PGPASSWORD"] = password;
        else psi.Environment.Remove("PGPASSWORD");
        psi.Environment["PGAPPNAME"] = "yadbc (dump)";
        psi.Environment["PGCONNECT_TIMEOUT"] = "10";

        var job = new Job(Guid.NewGuid().ToString("n")[..12], path);
        try
        {
            job.Process = Process.Start(psi) ?? throw new DumpException("pg_dump didn't start.");
        }
        catch (Win32Exception e)
        {
            throw new DumpException($"pg_dump didn't start: {e.Message}");
        }
        ChildProcessJob.Add(job.Process); // dies with yadbc instead of writing on
        _jobs[job.Id] = job;
        log.LogInformation("Dump {Id}: {Tool} {Version} → {Path}", job.Id, tool.Path, tool.Version, path);
        _ = job.WatchAsync(log);
        return job.Status();
    }

    public DumpStatus? Status(string id) => _jobs.TryGetValue(id, out var job) ? job.Status() : null;

    public bool Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out var job)) return false;
        job.Cancel();
        return true;
    }

    /// <summary>Shows the file in the OS file manager.</summary>
    public static void Reveal(string path)
    {
        if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (OperatingSystem.IsMacOS()) Process.Start("open", ["-R", path]);
        else Process.Start("xdg-open", [System.IO.Path.GetDirectoryName(path)!]);
    }

    public void Dispose()
    {
        foreach (var job in _jobs.Values) job.Cancel();
    }

    sealed class Job(string id, string path)
    {
        readonly Stopwatch _clock = Stopwatch.StartNew();
        readonly Lock _lock = new();
        readonly List<string> _errors = [];
        string _state = "running";
        string? _current;
        int _tables;
        long _elapsed;
        bool _cancelled;

        public string Id { get; } = id;
        public string Path { get; } = path;
        public Process Process { get; set; } = null!;
        public bool Running => _state == "running";

        public async Task WatchAsync(ILogger log)
        {
            try
            {
                // stdout stays empty with --file; drained anyway so pg_dump can never block on it.
                var stdout = Process.StandardOutput.ReadToEndAsync();
                while (await Process.StandardError.ReadLineAsync() is { } line)
                {
                    var text = line.StartsWith("pg_dump: ", StringComparison.Ordinal) ? line[9..] : line;
                    lock (_lock)
                    {
                        if (text.StartsWith("error:", StringComparison.Ordinal) || text.StartsWith("fatal:", StringComparison.Ordinal) || _errors.Count > 0)
                            _errors.Add(text);
                        else
                        {
                            _current = text;
                            if (text.StartsWith("dumping contents of table", StringComparison.Ordinal)) _tables++;
                        }
                    }
                }
                await stdout;
                await Process.WaitForExitAsync();
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Dump {Id}: lost track of pg_dump", Id);
            }
            lock (_lock)
            {
                _elapsed = _clock.ElapsedMilliseconds;
                _state = _cancelled ? "cancelled" : Process.HasExited && Process.ExitCode == 0 ? "done" : "failed";
                if (_state == "failed" && _errors.Count == 0) _errors.Add($"pg_dump exited with code {(Process.HasExited ? Process.ExitCode : -1)}.");
            }
            // Half a dump looks like a whole one later: don't leave it behind.
            if (_state != "done")
            {
                try
                {
                    File.Delete(Path);
                }
                catch (IOException)
                {
                }
            }
        }

        public void Cancel()
        {
            lock (_lock)
            {
                if (!Running) return;
                _cancelled = true;
            }
            try
            {
                Process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        public DumpStatus Status()
        {
            lock (_lock)
            {
                long bytes;
                try
                {
                    bytes = File.Exists(Path) ? new FileInfo(Path).Length : 0;
                }
                catch (IOException)
                {
                    bytes = 0;
                }
                return new DumpStatus(Id, _state, Path, _current, _tables, bytes, Running ? _clock.ElapsedMilliseconds : _elapsed,
                    _errors.Count > 0 ? string.Join('\n', _errors.Take(8)) : null);
            }
        }
    }
}
