using System.Text.Json.Serialization;
using Drivio.Core.Engine;
using Drivio.Core.FileSystem;

namespace Drivio.Ipc.Messages;

/// <summary>Who sends a shell request. Part of every request of the shell channel, which has no handshake.</summary>
/// <param name="ProtocolVersion">The protocol version the caller speaks. A server answers a version it does not serve with <see cref="IpcErrorCode.VersionMismatch"/>.</param>
/// <param name="ProcessId">The process id of the file manager (or other host) the integration runs in.</param>
/// <param name="SessionId">The Windows session of that process.</param>
/// <param name="Language">The culture name of the language the caller shows its menus in; <see langword="null"/> to use the application's presentation language. The engine writes menu captions in it.</param>
public sealed record ShellCaller(int ProtocolVersion, int ProcessId, int SessionId, string? Language = null);

/// <summary>A request of the shell channel: the caller's identification and the body, which is the same record the engine's item service takes.</summary>
/// <typeparam name="T">The type of the body.</typeparam>
/// <param name="Caller">Who asks.</param>
/// <param name="Body">What is asked.</param>
public sealed record ShellRequest<T>(ShellCaller Caller, T Body);

/// <summary>
/// The content of a drive's marker file: how the file-manager integration recognises a folder of the product
/// and learns which pipe to call - without a registry lookup, a path table or any knowledge of the product's
/// naming rules.
/// </summary>
/// <remarks>
/// <para><b>The file.</b> Every folder of a mounted drive whose shell integration is on answers an open of
/// the name <see cref="EngineLimits.ShellMarkerFileName"/> with a hidden, read-only file that exists only in
/// the drive's file system: it is not listed, never uploaded, and cannot be created, changed or deleted. Its
/// content is this record as one JSON object in UTF-8 without a byte-order mark, at most
/// <see cref="EngineLimits.ShellMarkerMaxBytes"/> bytes, written with <see cref="ShellJsonContext"/>: the top-level
/// member names are those given below, the members of the capabilities object are in camel case.</para>
/// <para><b>Who writes it.</b> The engine. The volume that serves the file knows nothing of this record: it
/// asks the engine for the bytes through <see cref="IShellMarkerSource"/> and treats them as opaque, and a
/// folder has a marker exactly while the engine supplies content.</para>
/// <para><b>Use.</b> The integration tests a folder for the file, reads it once per menu, and decides from
/// the flags alone which of its built-in entries (quick copy, move, delete, download) apply. It asks the
/// pipe only when it has something to ask: the menu when <see cref="HasCustomMenu"/> is set, and the
/// operation the user chose. A folder without the file is not one of the product's; the integration adds
/// nothing there. A drive whose shell integration is off has neither marker nor pipe.</para>
/// </remarks>
public sealed record ShellMarker
{
    /// <summary>The protocol name; <see cref="IpcProtocol.ShellProtocol"/>.</summary>
    [JsonPropertyName("protocol")]
    public string Protocol { get; init; } = IpcProtocol.ShellProtocol;

    /// <summary>The protocol version the drive's pipe speaks.</summary>
    [JsonPropertyName("version")]
    public int Version { get; init; } = IpcProtocol.Version;

    /// <summary>The drive.</summary>
    [JsonPropertyName("drive")]
    public required Guid DriveId { get; init; }

    /// <summary>The name of the drive's pipe, without the <c>\\.\pipe\</c> prefix.</summary>
    [JsonPropertyName("pipe")]
    public required string PipeName { get; init; }

    /// <summary>True for the marker read in the drive's root folder.</summary>
    [JsonPropertyName("root")]
    public bool IsRoot { get; init; }

    /// <summary>
    /// What the drive offers: the flags for the built-in quick operations, whether a menu is worth asking
    /// for, who handles a plain drop, and the spellings of the drive's root.
    /// </summary>
    [JsonPropertyName("capabilities")]
    public required DriveItemCapabilities Capabilities { get; init; }

    /// <summary>True when the drive has entries beyond the built-in quick operations. A shortcut to the same flag of <see cref="Capabilities"/>.</summary>
    [JsonIgnore]
    public bool HasCustomMenu => Capabilities.HasCustomMenu;
}

/// <summary>A request to disconnect the drive a shell pipe belongs to.</summary>
/// <param name="Force">Unmount even while programs have files open.</param>
public sealed record ShellDisconnectRequest(bool Force = false);

/// <summary>A request to connect the drive a shell pipe belongs to again now.</summary>
/// <param name="Interactive">True when the application may show a sign-in the storage asks for; false fails with "sign-in required" instead.</param>
public sealed record ShellConnectRequest(bool Interactive = true);
