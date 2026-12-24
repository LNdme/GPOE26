using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Chat.Service;

/// <summary>
/// Configuration du bac à sable Docker pour l'exécution de code Python (analyse de données, calculs, tests).
/// Désactivé par défaut (fail-closed) : aucune exécution n'est possible tant que l'opérateur n'a pas activé
/// `CodeSandbox:Enabled = true` et fourni une image Docker épinglée par digest (`@sha256:...`).
/// </summary>
public sealed class CodeSandboxOptions
{
    public bool Enabled { get; set; }
    public string Image { get; set; } = string.Empty;
    public bool RequireDigestPinnedImage { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 10;
    public int MemoryLimitMegabytes { get; set; } = 256;
    public int CpuLimitMilliCores { get; set; } = 1000;
    public int ProcessLimit { get; set; } = 32;
    public int MaxCodeBytes { get; set; } = 32 * 1024;
    public int MaxOutputBytes { get; set; } = 16 * 1024;
}

public sealed record CodeExecutionResult(
    bool Succeeded,
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    bool OutputTruncated,
    double DurationMilliseconds,
    string? Error = null);

public interface IPythonCodeSandbox
{
    bool IsAvailable { get; }

    Task<CodeExecutionResult> ExecuteAsync(string code, CancellationToken cancellationToken);
}

/// <summary>
/// Exécute un script Python dans un conteneur Docker éphémère, sans réseau, en lecture seule, sans privilèges,
/// avec limites mémoire/CPU/PID et lecture bornée de stdout/stderr.
/// </summary>
public sealed partial class DockerPythonSandbox(
    IOptions<CodeSandboxOptions> options,
    ILogger<DockerPythonSandbox> logger) : IPythonCodeSandbox
{
    private readonly CodeSandboxOptions _options = options.Value;

    public bool IsAvailable => IsValidConfiguration(_options, out _);

    public static bool IsValidConfiguration(CodeSandboxOptions options, out string? reason)
    {
        if (!options.Enabled)
        {
            reason = "Le bac à sable Python est désactivé sur ce serveur.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(options.Image))
        {
            reason = "Aucune image Docker n'est configurée pour le bac à sable Python.";
            return false;
        }
        if (options.Image.Any(char.IsWhiteSpace) || options.Image.Contains('\0'))
        {
            reason = "Le nom d'image Docker configuré est invalide.";
            return false;
        }
        if (options.RequireDigestPinnedImage && !IsDigestPinnedImage(options.Image))
        {
            reason = "L'image Docker du bac à sable doit être épinglée par digest (@sha256:...).";
            return false;
        }
        reason = null;
        return true;
    }

    public static bool IsDigestPinnedImage(string image) =>
        DigestImageRegex().IsMatch(image.Trim());

    public static IReadOnlyList<string> BuildDockerArguments(CodeSandboxOptions options)
    {
        var memoryMb = Math.Clamp(options.MemoryLimitMegabytes, 64, 1024);
        var cpuMillis = Math.Clamp(options.CpuLimitMilliCores, 100, 2000);
        var pids = Math.Clamp(options.ProcessLimit, 8, 128);
        var cpuString = (cpuMillis / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);

        return
        [
            "run",
            "--rm",
            "--interactive",
            "--pull=never",
            "--read-only",
            "--cap-drop=ALL",
            "--security-opt=no-new-privileges",
            "--user=65532:65532",
            "--network", "none",
            "--memory", $"{memoryMb}m",
            "--cpus", cpuString,
            "--pids-limit", pids.ToString(CultureInfo.InvariantCulture),
            "--tmpfs", "/tmp:rw,noexec,nosuid,nodev,size=16m",
            "--env", "PYTHONDONTWRITEBYTECODE=1",
            "--env", "PYTHONIOENCODING=utf-8",
            "--env", "HOME=/tmp",
            options.Image.Trim(),
            "python3",
            "-I",
            "-"
        ];
    }

    public async Task<CodeExecutionResult> ExecuteAsync(string code, CancellationToken cancellationToken)
    {
        if (!IsValidConfiguration(_options, out var configError))
            return new CodeExecutionResult(false, -1, "", "", false, false, 0, configError);

        if (string.IsNullOrWhiteSpace(code))
            return new CodeExecutionResult(false, -1, "", "", false, false, 0, "Le code Python est vide.");

        var maxCodeBytes = Math.Clamp(_options.MaxCodeBytes, 1024, 128 * 1024);
        if (Encoding.UTF8.GetByteCount(code) > maxCodeBytes)
            return new CodeExecutionResult(false, -1, "", "", false, false, 0, $"Le script dépasse la taille maximale de {maxCodeBytes} octets.");

        var timeoutSeconds = Math.Clamp(_options.TimeoutSeconds, 1, 30);
        var maxOutputBytes = Math.Clamp(_options.MaxOutputBytes, 1024, 64 * 1024);

        var startInfo = new ProcessStartInfo
        {
            FileName = "docker",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        foreach (var arg in BuildDockerArguments(_options))
            startInfo.ArgumentList.Add(arg);

        var startedAt = Stopwatch.GetTimestamp();
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return new CodeExecutionResult(false, -1, "", "", false, false, 0, "Impossible de lancer Docker.");
        }
        catch (Exception ex)
        {
            logger.LogWarning("Sandbox Docker startup failed ({FailureType})", ex.GetType().Name);
            return new CodeExecutionResult(false, -1, "", "", false, false, 0, "Le moteur Docker du bac à sable est indisponible.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var token = timeoutCts.Token;

        var stdoutTask = ReadBoundedAsync(process.StandardOutput.BaseStream, maxOutputBytes, token);
        var stderrTask = ReadBoundedAsync(process.StandardError.BaseStream, maxOutputBytes, token);

        try
        {
            await process.StandardInput.WriteAsync(code.AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Le conteneur peut se fermer avant la fin de l'écriture stdin (image absente, etc.)
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            KillSafely(process);
            return new CodeExecutionResult(false, -1, "", "", TimedOut: true, OutputTruncated: false,
                Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                $"Temps limite d'exécution dépassé ({timeoutSeconds} s).");
        }

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            KillSafely(process);
        }
        catch (OperationCanceledException)
        {
            KillSafely(process);
            throw;
        }

        var (stdout, outTrunc) = await SafeAwaitReadAsync(stdoutTask);
        var (stderr, errTrunc) = await SafeAwaitReadAsync(stderrTask);
        var durationMs = Math.Round(Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, 1);

        if (timedOut)
        {
            return new CodeExecutionResult(false, -1, stdout, stderr, TimedOut: true, outTrunc || errTrunc, durationMs,
                $"Temps limite d'exécution dépassé ({timeoutSeconds} s).");
        }

        var exitCode = process.ExitCode;
        return new CodeExecutionResult(
            Succeeded: exitCode == 0,
            ExitCode: exitCode,
            Stdout: stdout,
            Stderr: stderr,
            TimedOut: false,
            OutputTruncated: outTrunc || errTrunc,
            DurationMilliseconds: durationMs);
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[Math.Min(4096, maxBytes)];
        using var memory = new MemoryStream();
        var truncated = false;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;

            var remaining = maxBytes - (int)memory.Length;
            if (remaining > 0)
                memory.Write(buffer, 0, Math.Min(read, remaining));
            if (read > remaining)
                truncated = true;
        }

        return (Encoding.UTF8.GetString(memory.ToArray()), truncated);
    }

    private static async Task<(string Text, bool Truncated)> SafeAwaitReadAsync(Task<(string Text, bool Truncated)> task)
    {
        try { return await task; }
        catch { return ("", false); }
    }

    private static void KillSafely(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch { /* processus déjà terminé */ }
    }

    [GeneratedRegex(@"^[^\s@]+@sha256:[0-9a-f]{64}$", RegexOptions.IgnoreCase)]
    private static partial Regex DigestImageRegex();
}
