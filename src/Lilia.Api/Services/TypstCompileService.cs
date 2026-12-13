using System.Diagnostics;
using System.Text;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Import.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Services;

/// <summary>
/// Invokes the Typst CLI to compile a Typst source string to PDF or
/// SVG. Strategic role: the FAST half of the hybrid compile pipeline
/// — Typst handles live-preview compiles in &lt;500ms (vs pdflatex's
/// 8-30s); pdflatex stays on the publication-export path.
///
/// Uses a temp-dir-per-compile pattern: each compile writes its source
/// + asset bundle to its own scratch directory, runs typst-cli with
/// that as cwd, then cleans up. Resilient to concurrent compiles
/// (different temp dirs) and to CLI failures (process exit code +
/// captured stderr).
///
/// Production deployment: typst CLI must be present in the API
/// container. Dockerfile snippet documented in the FT-TYPST-001 spec.
/// In dev: install via `~/.local/bin/typst` (see binary releases at
/// https://github.com/typst/typst/releases).
///
/// Telemetry: every compile failure writes a `partial_parse` event
/// with `source_format='typst'` so we see real-world Typst quirks
/// (catalog gaps, font missing, etc.) as users hit them.
///
/// Sandbox (13 Dec 2026, the Typst beta audit B6): given a <see cref="TypstSandbox"/> (the API's, through DI), every
/// <c>typst compile</c> and <c>typst eval</c> runs in bubblewrap as the Typst app's do: no network, only the compile's
/// own folder writable, nothing else of the server readable but /usr and the font configuration. Before, the LaTeX app's
/// Typst preview and exports ran Typst bare, as the API's own user. Without bubblewrap a compile fails (it never falls
/// back to running bare); <c>TypstApp:Sandbox=none</c> is the switch for a machine without it. Constructed without a
/// sandbox (the tests' <c>new TypstCompileService()</c>), Typst runs bare as before.
/// </summary>
public class TypstCompileService : ITypstCompileService
{
    private readonly ILogger<TypstCompileService> _logger;
    private readonly IImportTelemetrySink _telemetry;
    private readonly TypstCompileOptions _options;
    private readonly TypstSandbox? _sandbox;

    public TypstCompileService(
        ILogger<TypstCompileService>? logger = null,
        IImportTelemetrySink? telemetry = null,
        TypstCompileOptions? options = null,
        TypstSandbox? sandbox = null)
    {
        _logger = logger ?? NullLogger<TypstCompileService>.Instance;
        _telemetry = telemetry ?? new NoopImportTelemetrySink();
        _options = options ?? new TypstCompileOptions();
        _sandbox = sandbox;
    }

    /// <summary>Whether Typst runs in bubblewrap here (a sandbox given, and not set to "none").</summary>
    internal bool Sandboxed => _sandbox?.Sandboxed == true;

    /// <summary>
    /// The process for <c>typst &lt;args&gt;</c> in <paramref name="workDir"/>: through the sandbox when there is one
    /// (which throws <see cref="InvalidOperationException"/> without bubblewrap), else the binary itself.
    /// </summary>
    internal ProcessStartInfo Prepare(string binary, string workDir, IReadOnlyList<string> args)
    {
        if (_sandbox is not null) return _sandbox.Build(workDir, args);
        var psi = new ProcessStartInfo
        {
            FileName = binary,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>Starts it: from the sandbox's own thread when sandboxed (its <c>--die-with-parent</c> needs one that lives).</summary>
    private async Task<Process> StartAsync(ProcessStartInfo psi)
    {
        if (_sandbox is not null) return await _sandbox.StartAsync(psi);
        var proc = new Process { StartInfo = psi };
        proc.Start();
        return proc;
    }

    /// <summary>
    /// Compile a Typst source string to the requested output format.
    /// Returns success + bytes on the happy path; failure + error
    /// message + stderr on the unhappy path. Never throws — every
    /// failure mode flows through TypstCompileResult.
    /// </summary>
    public Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format = TypstOutputFormat.Svg,
        CancellationToken ct = default) =>
        CompileAsync(source, format, assetFiles: null, binaryAssets: null, ct);

    /// <summary>Text siblings only — the shape most callers still want.</summary>
    public Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format,
        IReadOnlyDictionary<string, string>? assetFiles,
        CancellationToken ct = default) =>
        CompileAsync(source, format, assetFiles, binaryAssets: null, ct);

    public Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format,
        IReadOnlyDictionary<string, string>? assetFiles,
        IReadOnlyDictionary<string, byte[]>? binaryAssets,
        CancellationToken ct = default) =>
        CompileAsync(source, format, assetFiles, binaryAssets, evalAfter: null, ct);

    public Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format,
        IReadOnlyDictionary<string, string>? assetFiles,
        IReadOnlyDictionary<string, byte[]>? binaryAssets,
        string? evalAfter,
        CancellationToken ct = default) =>
        CompileAsync(source, format, assetFiles, binaryAssets, evalAfter, TypstPdfStandard.Default, ct);

    public async Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format,
        IReadOnlyDictionary<string, string>? assetFiles,
        IReadOnlyDictionary<string, byte[]>? binaryAssets,
        string? evalAfter,
        TypstPdfStandard standard,
        CancellationToken ct = default)
    {
        using var timed = Lilia.Core.Diagnostics.Timing.Measure("typst.compile");
        var binary = ResolveBinary();
        if (binary is null)
        {
            return TypstCompileResult.Failure(
                "Typst binary not found. Install via the binary release " +
                "(https://github.com/typst/typst/releases) or set the " +
                $"{TypstBinaryEnvVar} environment variable to its full path.");
        }

        var workDir = Path.Combine(Path.GetTempPath(), $"typst-compile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            var sourceFile = Path.Combine(workDir, "main.typ");
            var outputExt = format switch
            {
                TypstOutputFormat.Pdf => "pdf",
                TypstOutputFormat.Svg => "svg",
                TypstOutputFormat.Png => "png",
                _ => "svg",
            };
            // A multi-page document cannot be written to a single SVG: typst
            // refuses with "cannot export multiple images without a page
            // number template". Naming the output main-{p}.svg satisfies it,
            // and the first page is what a preview wants. PDF is inherently
            // multi-page and takes the plain name.
            var multiPageSvg = format == TypstOutputFormat.Svg;
            var outputFile = Path.Combine(workDir,
                multiPageSvg ? $"main-{{p}}.{outputExt}" : $"main.{outputExt}");

            await File.WriteAllTextAsync(sourceFile, source, Encoding.UTF8, ct);

            // Optional sibling files (references.bib, image assets, etc.).
            // Filenames are taken at face value — caller must keep them
            // safe (no traversal). Anything outside the work dir is
            // silently skipped to keep this hardened against bad input.
            if (assetFiles is { Count: > 0 })
            {
                foreach (var (name, content) in assetFiles)
                {
                    if (string.IsNullOrWhiteSpace(name) || name.Contains("..") || Path.IsPathRooted(name))
                        continue;
                    var path = Path.Combine(workDir, name);
                    if (!path.StartsWith(workDir, StringComparison.Ordinal)) continue;
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    await File.WriteAllTextAsync(path, content, Encoding.UTF8, ct);
                }
            }

            // Images are bytes, and the text channel above cannot carry them —
            // WriteAllTextAsync would mangle a PNG beyond recognition. Without
            // this there was no way to put a figure where Typst could open it,
            // so every one rendered as a grey placeholder.
            if (binaryAssets is { Count: > 0 })
            {
                foreach (var (name, payload) in binaryAssets)
                {
                    if (string.IsNullOrWhiteSpace(name) || name.Contains("..") || Path.IsPathRooted(name))
                        continue;
                    var path = Path.Combine(workDir, name);
                    if (!path.StartsWith(workDir, StringComparison.Ordinal)) continue;
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    await File.WriteAllBytesAsync(path, payload, ct);
                }
            }

            // One of Typst's compile slots (CompileSlots.TypstLine: its own, so a sub-second compile never
            // waits behind LaTeX); a request the browser gave up on stops here or, once running, below.
            ct = Lilia.Engines.CompileSlots.With(ct);
            using var slot = await Lilia.Engines.CompileSlots.EnterTypstAsync(ct);
            var stopwatch = Stopwatch.StartNew();
            var args = new List<string> { "compile", "--root", workDir };
            // The accessible PDF (launch-bot #259, 19 Nov 2026): Typst writes PDF/UA-1 and refuses, with an error, what
            // the standard forbids (no title, an image without alt text, maths without alt text, a skipped heading level).
            if (standard == TypstPdfStandard.Ua1 && format == TypstOutputFormat.Pdf)
                args.AddRange(["--pdf-standard", "ua-1"]);
            args.Add(sourceFile);
            args.Add(outputFile);

            ProcessStartInfo psi;
            try
            {
                psi = Prepare(binary, workDir, args);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Typst compile refused: the sandbox cannot run");
                return TypstCompileResult.Failure($"Typst cannot run in its sandbox: {ex.Message}");
            }

            using var proc = await StartAsync(psi);
            var stderrSb = new StringBuilder();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null) lock (stderrSb) stderrSb.AppendLine(e.Data);
            };
            proc.OutputDataReceived += (_, _) => { };
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();

            // Apply per-compile timeout to keep one bad doc from
            // wedging the worker.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_options.PerCompileTimeout);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The caller gave up: stop the compile rather than let it finish for nobody.
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                _telemetry.Record(new ImportTelemetryRecord
                {
                    EventKind = "partial_parse",
                    Severity = "warn",
                    SourceFormat = "typst",
                    TokenOrEnv = "compile_timeout",
                    SampleText = source.Length > 200 ? source[..200] : source,
                });
                return TypstCompileResult.Failure(
                    $"Typst compile timed out after {_options.PerCompileTimeout.TotalSeconds}s");
            }

            stopwatch.Stop();
            // WaitForExitAsync waits for the redirected streams to reach their end, so stderr is complete here.
            string stderr;
            lock (stderrSb) stderr = stderrSb.ToString();

            if (proc.ExitCode != 0)
            {
                _logger.LogWarning(
                    "Typst compile failed (exit={ExitCode}, ms={Ms}): {Stderr}",
                    proc.ExitCode, stopwatch.ElapsedMilliseconds, stderr);
                _telemetry.Record(new ImportTelemetryRecord
                {
                    EventKind = "partial_parse",
                    Severity = "warn",
                    SourceFormat = "typst",
                    TokenOrEnv = "compile_error",
                    SampleText = stderr.Length > 200 ? stderr[..200] : stderr,
                });
                return TypstCompileResult.Failure(stderr.Length > 0
                    ? stderr
                    : $"Typst compile exited with code {proc.ExitCode}");
            }

            // With a {p} template typst writes main-1.svg, main-2.svg, … so
            // the path it was given never exists. A preview shows one page;
            // take the first.
            if (multiPageSvg)
            {
                var pages = Directory.GetFiles(workDir, $"main-*.{outputExt}");
                Array.Sort(pages, StringComparer.Ordinal);
                if (pages.Length > 0) outputFile = pages[0];
            }

            if (!File.Exists(outputFile))
            {
                return TypstCompileResult.Failure(
                    $"Typst reported success but {outputExt} output not found");
            }

            var bytes = await File.ReadAllBytesAsync(outputFile, ct);
            var evaluated = evalAfter is null
                ? null
                : await EvaluateAsync(binary, workDir, sourceFile, evalAfter, ct);
            return TypstCompileResult.Ok(bytes, format, stopwatch.Elapsed, evaluated);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* ignore cleanup failures */ }
        }
    }

    /// <summary>
    /// <c>typst eval &lt;expression&gt; --in main.typ</c>, in the compile's own
    /// directory while its files are still there — so images and the .bib
    /// resolve exactly as they did for the PDF. Returns the JSON typst prints,
    /// or null on any failure: what is evaluated is a by-product of the PDF,
    /// and never a reason to fail it.
    /// </summary>
    private async Task<string?> EvaluateAsync(
        string binary, string workDir, string sourceFile, string expression, CancellationToken ct)
    {
        try
        {
            var psi = Prepare(binary, workDir, ["eval", expression, "--in", sourceFile, "--root", workDir]);
            using var proc = await StartAsync(psi);
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_options.PerCompileTimeout);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            if (proc.ExitCode != 0)
            {
                _logger.LogWarning("Typst eval failed (exit={ExitCode}): {Stderr}", proc.ExitCode, await stderr);
                return null;
            }
            return (await stdout).Trim();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Typst eval could not run");
            return null;
        }
    }

    /// <summary>
    /// Resolve the typst binary path. Order:
    ///   1. <c>TYPST_BINARY</c> env var (explicit override)
    ///   2. <c>~/.local/bin/typst</c> (dev install location)
    ///   3. <c>/usr/local/bin/typst</c> (production container default)
    ///   4. <c>typst</c> on PATH
    ///
    /// Returns null if nothing resolves so the caller can degrade
    /// gracefully (PreviewService falls back to pdflatex).
    /// </summary>
    internal static string? ResolveBinary()
    {
        var env = Environment.GetEnvironmentVariable(TypstBinaryEnvVar);
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

        // Candidate basenames: Windows installs are typst.exe; Linux/mac
        // containers (Dockerfile) ship bare `typst`.
        var names = OperatingSystem.IsWindows()
            ? new[] { "typst.exe", "typst" }
            : new[] { "typst" };

        static string? FirstExisting(params string[] paths)
        {
            foreach (var p in paths)
            {
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            }
            return null;
        }

        // Common install locations (dev + container).
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var name in names)
        {
            var hit = FirstExisting(
                Path.Combine(home, ".local", "bin", name),
                Path.Combine(home, ".cargo", "bin", name),
                // WinGet shim directory (winget install Typst.Typst)
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "WinGet", "Links", name),
                Path.Combine("/usr/local/bin", name),
                Path.Combine("/usr/bin", name));
            if (hit is not null) return hit;
        }

        // PATH lookup as last resort.
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                foreach (var name in names)
                {
                    var candidate = Path.Combine(dir.Trim(), name);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }

        return null;
    }

    private const string TypstBinaryEnvVar = "TYPST_BINARY";

    /// <summary>
    /// The Typst release Lilia's output and real-TeX tests were checked with (14 Nov 2026). Nothing installs or pins
    /// the binary: it is whatever <see cref="ResolveBinary"/> finds, so a quiet upgrade could change previews. Start-up
    /// logs the version found and warns when it isn't this one. After a deliberate upgrade: run the real-TeX tests,
    /// then change this and <c>CompileCache.ProcedureVersion</c>.
    /// </summary>
    internal const string ExpectedVersion = "0.15.1";

    /// <summary>"typst 0.15.1 (9dfd3a08)" → "0.15.1"; null when the output isn't a version line.</summary>
    internal static string? ParseVersion(string? output)
    {
        var m = System.Text.RegularExpressions.Regex.Match(output ?? "", @"^\s*typst\s+v?(\d+\.\d+\.\d+[\w.-]*)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>The start-up line for the Typst binary found (or not), compared with <see cref="ExpectedVersion"/>.</summary>
    internal static (string Line, bool Warn) BootLine(string? path, string? version, string expected = ExpectedVersion)
    {
        if (path is null)
            return ($"[BOOT] Typst NOT FOUND: previews fall back to LaTeX (set {TypstBinaryEnvVar} to the binary)", true);
        if (version is null)
            return ($"[BOOT] Typst at {path} did not report its version: previews may fail", true);
        if (version == expected)
            return ($"[BOOT] Typst {version} ready: {path}", false);
        return ($"[BOOT] Typst {version} at {path} is NOT the checked {expected}: previews may differ. Run the real-TeX tests, " +
                "then update TypstCompileService.ExpectedVersion and CompileCache.ProcedureVersion", true);
    }

    /// <summary>Finds the binary and asks its version (5 s at most). For the start-up line.</summary>
    internal static async Task<(string? Path, string? Version)> DescribeBinaryAsync()
    {
        var path = ResolveBinary();
        if (path is null) return (null, null);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var psi = new System.Diagnostics.ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("--version");
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return (path, null);
            var output = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            return (path, ParseVersion(output));
        }
        catch (Exception)
        {
            return (path, null);
        }
    }
}

public interface ITypstCompileService
{
    Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format = TypstOutputFormat.Svg,
        CancellationToken ct = default);

    /// <summary>
    /// Compile with sibling files written into the temp work dir
    /// alongside <c>main.typ</c>. Used by the preview path to drop a
    /// generated <c>references.bib</c> next to the source so
    /// <c>#bibliography("references.bib")</c> resolves at compile
    /// time. Filenames must be relative and must not traverse out
    /// of the work dir; anything else is silently skipped.
    ///
    /// <para><paramref name="binaryAssets"/> carries images. They cannot go
    /// through <paramref name="assetFiles"/>: that writes UTF-8 text, which
    /// mangles a PNG beyond recognition.</para>
    /// </summary>
    /// <summary>Text siblings only.</summary>
    Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format,
        IReadOnlyDictionary<string, string>? assetFiles,
        CancellationToken ct = default);

    Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format,
        IReadOnlyDictionary<string, string>? assetFiles,
        IReadOnlyDictionary<string, byte[]>? binaryAssets,
        CancellationToken ct = default);

    /// <summary>
    /// As above, then evaluate <paramref name="evalAfter"/> against the same
    /// source (<c>typst eval</c>) and return its JSON in
    /// <see cref="TypstCompileResult.Evaluated"/>. The preview uses it to read
    /// back the numbers it gave each label.
    /// </summary>
    Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format,
        IReadOnlyDictionary<string, string>? assetFiles,
        IReadOnlyDictionary<string, byte[]>? binaryAssets,
        string? evalAfter,
        CancellationToken ct = default);

    /// <summary>
    /// As above, with the PDF standard Typst must meet (<see cref="TypstPdfStandard.Ua1"/>: the accessible PDF,
    /// launch-bot #259, 19 Nov 2026). Ignored for SVG and PNG.
    /// </summary>
    Task<TypstCompileResult> CompileAsync(
        string source,
        TypstOutputFormat format,
        IReadOnlyDictionary<string, string>? assetFiles,
        IReadOnlyDictionary<string, byte[]>? binaryAssets,
        string? evalAfter,
        TypstPdfStandard standard,
        CancellationToken ct = default);
}

/// <summary>The PDF standard a Typst compile enforces (launch-bot #259, 19 Nov 2026).</summary>
public enum TypstPdfStandard
{
    /// <summary>Typst's own PDF: what every preview and normal Typst PDF is.</summary>
    Default,
    /// <summary>PDF/UA-1 (<c>--pdf-standard ua-1</c>): tagged, titled, every image and equation with alt text.</summary>
    Ua1,
}

public enum TypstOutputFormat
{
    Svg,
    Pdf,
    Png,
}

public class TypstCompileOptions
{
    /// <summary>Hard timeout per compile. Keeps a runaway document from
    /// wedging the worker thread. Defaults to 30s — plenty for typical
    /// docs which compile in &lt;500ms.</summary>
    public TimeSpan PerCompileTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

public sealed class TypstCompileResult
{
    public bool Success { get; private init; }
    public byte[]? Output { get; private init; }
    public TypstOutputFormat Format { get; private init; }
    public TimeSpan Elapsed { get; private init; }
    public string? Error { get; private init; }
    /// <summary>What <c>evalAfter</c> evaluated to, as JSON; null when not asked or it failed.</summary>
    public string? Evaluated { get; private init; }

    public static TypstCompileResult Ok(byte[] output, TypstOutputFormat format, TimeSpan elapsed, string? evaluated = null) =>
        new() { Success = true, Output = output, Format = format, Elapsed = elapsed, Evaluated = evaluated };

    public static TypstCompileResult Failure(string error) =>
        new() { Success = false, Error = error };
}
