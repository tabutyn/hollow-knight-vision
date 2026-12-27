using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Json;

namespace HollowKnightVision.Desktop;

/// <summary>Starts an installed local Ollama server only when requested by the user.</summary>
internal sealed class LinuxOllamaSession : IDisposable
{
    private sealed record VersionReply(string? Version);
    private static readonly HttpClient Local = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
    private static readonly Uri VersionUrl = new("http://127.0.0.1:11434/api/version");
    private Process? owned;
    private Task<string?>? startupError;
    private bool disposed;

    internal async Task EnsureRunningAsync(CancellationToken token)
    {
        if (await IsRunningAsync(token)) return;
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (owned is null || owned.HasExited)
        {
            owned?.Dispose();
            owned = null;
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "ollama");
            var start = new ProcessStartInfo(File.Exists(path) ? path : "ollama")
            {
                UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            start.ArgumentList.Add("serve");
            start.Environment["OLLAMA_HOST"] = "127.0.0.1:11434";
            try { owned = Process.Start(start) ?? throw new IOException("Could not start local Ollama."); }
            catch (Win32Exception e) when (e.NativeErrorCode == 2)
            { throw new FileNotFoundException("Install Ollama for Linux before loading a model.", e); }
            _ = DrainAsync(owned.StandardOutput);
            startupError = DrainAsync(owned.StandardError);
        }
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(12))
        {
            token.ThrowIfCancellationRequested();
            if (await IsRunningAsync(token)) return;
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (owned.HasExited)
                throw new IOException(await startupError! ?? "Local Ollama exited before it was ready.");
            await Task.Delay(200, token);
        }
        throw new TimeoutException("Local Ollama did not start within twelve seconds.");
    }

    private static async Task<bool> IsRunningAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            using var response = await Local.GetAsync(VersionUrl, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<VersionReply>(
                cancellationToken: timeout.Token).ConfigureAwait(false) is { Version.Length: > 0 };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException or NotSupportedException) { return false; }
    }

    private static async Task<string?> DrainAsync(StreamReader reader)
    {
        string? last = null;
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                if (!string.IsNullOrWhiteSpace(line)) last = line;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        return last;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (owned is null) return;
        try
        {
            if (!owned.HasExited) owned.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        finally { owned.Dispose(); }
    }
}
