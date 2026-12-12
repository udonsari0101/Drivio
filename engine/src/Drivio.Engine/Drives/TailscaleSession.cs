using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Drivio.Core.Drives;
using Drivio.Core.Engine;
using Drivio.Core.Providers;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>One userspace Tailscale node and its authenticated SOCKS5 listener.</summary>
internal sealed class TailscaleSession(Process child, ProviderProxy proxy, Task drainOutput, Task drainErrors) : IAsyncDisposable
{
    private int _disposed;

    public ProviderProxy Proxy => proxy;
    public bool IsRunning
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;
            try { return !child.HasExited; }
            catch (InvalidOperationException) { return false; } // Disposed by the last lease.
        }
    }

    public static async Task<TailscaleSession> StartAsync(EngineContext engine, InteractionSubject subject, bool interactive,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Drivio.Tailscale.exe" : "Drivio.Tailscale");
        if (!File.Exists(executable))
        {
            throw StorageException.InvalidConfiguration(DriveOptionKeys.UseProxy, "the Drivio Tailscale component is missing");
        }

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
        };
        Process process;
        try
        {
            process = Process.Start(start) ?? throw StorageException.Offline("The Drivio Tailscale component did not start.");
        }
        catch (Win32Exception)
        {
            throw StorageException.Offline("The Drivio Tailscale component could not start.");
        }

        Task errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        bool ownsProcess = true;
        BrowserInteraction? interaction = null;
        Uri? signInUri = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            string stateDirectory = Path.Combine(engine.Paths.SecretsDirectory, "tunnels", "tailscale");
            string request = JsonSerializer.Serialize(new { stateDirectory, hostname = "drivio" });
            await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

            while (true)
            {
                Task<string?> reply = process.StandardOutput.ReadLineAsync(timeout.Token).AsTask();
                if (interaction is not null && await Task.WhenAny(reply, interaction.Ended).ConfigureAwait(false) == interaction.Ended)
                {
                    InteractionOutcomes.ThrowIfNotAnswered(await interaction.Ended.ConfigureAwait(false), "Tailscale sign-in", cancellationToken);
                    throw StorageException.InteractionRequired("Tailscale sign-in");
                }

                string? line = await reply.ConfigureAwait(false);
                if (line is null || line.Length > 8192)
                {
                    throw StorageException.Offline("The Drivio Tailscale component ended before it was ready.");
                }

                using JsonDocument parsed = JsonDocument.Parse(line);
                JsonElement message = parsed.RootElement;
                if (message.TryGetProperty("authUrl", out JsonElement auth))
                {
                    if (!interactive)
                    {
                        throw StorageException.InteractionRequired("Tailscale sign-in");
                    }
                    if (!TryGetSignInUri(auth.GetString(), out Uri? uri))
                    {
                        throw StorageException.InvalidConfiguration(DriveOptionKeys.UseProxy, "the helper returned an unrecognized Tailscale sign-in address");
                    }
                    if (uri != signInUri)
                    {
                        interaction?.Dispose();
                        interaction = OpenBrowser(engine, subject, uri!, timeout.Token);
                        signInUri = uri;
                    }
                    continue;
                }

                ProviderProxy tunnel = ReadProxy(message);
                interaction?.Complete();
                Task output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                ownsProcess = false;
                return new TailscaleSession(process, tunnel, output, errors);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw StorageException.Timeout("starting or signing in to Tailscale");
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException)
        {
            throw StorageException.Offline("The Drivio Tailscale component did not provide a usable connection.");
        }
        finally
        {
            interaction?.Dispose();
            if (ownsProcess)
            {
                await StopAsync(process, errors).ConfigureAwait(false);
            }
        }
    }

    internal static bool TryGetSignInUri(string? value, out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && (uri.IdnHost == "login.tailscale.com" || uri.IdnHost == "controlplane.tailscale.com");

    private static BrowserInteraction OpenBrowser(EngineContext engine, InteractionSubject subject, Uri uri, CancellationToken cancellationToken)
    {
        BrowserSettings browser = engine.CurrentSettings.Browser;
        var request = new InteractionRequest
        {
            Id = Guid.NewGuid(), Kind = InteractionKind.BrowserSignIn,
            DriveId = subject.DriveId, DriveName = subject.DriveName, StorageKey = subject.StorageKey,
            BrowserSignIn = new BrowserSignInRequest
            {
                AuthorizationUri = uri, BrowserId = browser.BrowserId, UsePrivateWindow = browser.UsePrivateWindow,
                ServiceName = "Tailscale",
            },
        };
        BrowserInteraction? interaction = engine.Broker.StartBrowser(request, TimeSpan.FromMinutes(5), cancellationToken, out InteractionEnd? refusal);
        if (interaction is null)
        {
            InteractionOutcomes.ThrowIfNotAnswered(refusal!, "Tailscale sign-in", cancellationToken);
            throw StorageException.InteractionRequired("Tailscale sign-in");
        }
        return interaction;
    }

    private static ProviderProxy ReadProxy(JsonElement message)
    {
        if (!message.TryGetProperty("port", out JsonElement value) || !value.TryGetInt32(out int port)
            || port is < 1 or > 65535 || !message.TryGetProperty("username", out JsonElement user)
            || user.GetString() is not { Length: > 0 and <= 255 } username
            || !message.TryGetProperty("password", out JsonElement secret) || secret.GetString() is not { Length: > 0 and <= 255 } password)
        {
            throw StorageException.Offline("The Drivio Tailscale component could not start its private proxy.");
        }
        return new ProviderProxy { Kind = ProxyKind.Socks5, Host = "127.0.0.1", Port = port, UserName = username, Password = password };
    }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
        ? StopAsync(child, drainErrors, drainOutput) : ValueTask.CompletedTask;

    private static async ValueTask StopAsync(Process process, params Task[] drains)
    {
        using (process)
        {
            try
            {
                process.StandardInput.Close();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch (Exception end) when (end is Win32Exception or InvalidOperationException)
                {
                    // The helper can exit between the timeout and the termination request.
                }
            }
            try { await Task.WhenAll(drains).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or TimeoutException)
            {
                // Do not hold the shared route gate on broken or inherited process pipes.
            }
        }
    }
}
