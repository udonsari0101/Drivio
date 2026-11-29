using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Drivio.Core.Providers;
using Drivio.Core.Security;
using Drivio.Core.Settings;
using Drivio.Core.Storage;

namespace Drivio.Engine.Runtime;

/// <summary>Owns one userspace WireGuard helper and its private loopback proxy.</summary>
internal sealed class WireGuardTunnel : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(2);
    private readonly Process _process;
    private int _disposed;

    private WireGuardTunnel(Process process, ProviderProxy proxy)
    {
        _process = process;
        Proxy = proxy;
    }

    public ProviderProxy Proxy { get; }

    public bool IsRunning
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            try
            {
                return !_process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    public static async Task<WireGuardTunnel> StartAsync(string configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(configuration))
        {
            throw StorageException.MissingSetting(DriveSecretKeys.WireGuardConfiguration);
        }

        if (System.Text.Encoding.UTF8.GetByteCount(configuration) > WireGuardProfileFile.MaxBytes)
        {
            throw InvalidConfiguration("the imported file exceeds the supported size");
        }

        string file = Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "Drivio.WireGuard.exe" : "Drivio.WireGuard");
        if (!File.Exists(file))
        {
            throw InvalidConfiguration("the Drivio WireGuard component is missing");
        }

        var process = new Process
        {
            StartInfo = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        bool started = false;
        bool retained = false;
        try
        {
            started = process.Start();
            if (!started)
            {
                throw InvalidConfiguration("the Drivio WireGuard component could not start");
            }

            // Configuration stays in the inherited pipe. Only the parent reads the proxy credentials.
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(StartTimeout);
            Stream input = process.StandardInput.BaseStream;
            await JsonSerializer.SerializeAsync(input, new { config = configuration }, cancellationToken: deadline.Token)
                .ConfigureAwait(false);
            await input.WriteAsync("\n"u8.ToArray(), deadline.Token).ConfigureAwait(false);
            await input.FlushAsync(deadline.Token).ConfigureAwait(false);
            string? line = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            TunnelReady? ready = line is { Length: > 0 and <= 2_048 } ? JsonSerializer.Deserialize<TunnelReady>(line) : null;
            if (ready is null || ready.Port is < 1 or > 65535
                || !IsCredential(ready.UserName) || !IsCredential(ready.Password) || process.HasExited)
            {
                throw InvalidConfiguration("the tunnel could not start with this configuration");
            }

            var tunnel = new WireGuardTunnel(process, new ProviderProxy
            {
                Kind = ProxyKind.Socks5,
                Host = "127.0.0.1",
                Port = ready.Port,
                UserName = ready.UserName,
                Password = ready.Password,
            });
            retained = true;
            return tunnel;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw StorageException.Timeout("starting the WireGuard tunnel");
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or JsonException)
        {
            throw InvalidConfiguration("the Drivio WireGuard component could not initialize the tunnel");
        }
        finally
        {
            if (!retained)
            {
                if (started)
                {
                    await StopAsync(process).ConfigureAwait(false);
                }

                process.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                await StopAsync(_process).ConfigureAwait(false);
            }
            finally
            {
                _process.Dispose();
            }
        }
    }

    private static async Task StopAsync(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // A helper that closed its pipe may already be exiting.
        }

        using var exit = new CancellationTokenSource(ExitTimeout);
        try
        {
            await process.WaitForExitAsync(exit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill();
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
                // It may have exited between the timeout and Kill.
            }
        }
    }

    private static bool IsCredential(string? value) =>
        value is { Length: > 0 and <= 255 } && value.All(char.IsAsciiLetterOrDigit);

    private static StorageException InvalidConfiguration(string reason) =>
        StorageException.InvalidConfiguration(DriveSecretKeys.WireGuardConfiguration, reason);

    private sealed record TunnelReady(
        [property: JsonPropertyName("port")] int Port,
        [property: JsonPropertyName("username")] string? UserName,
        [property: JsonPropertyName("password")] string? Password);
}
