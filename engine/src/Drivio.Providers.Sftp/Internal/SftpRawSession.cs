using System.Globalization;
using System.Reflection;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Drivio.Providers.Sftp.Internal;

/// <summary>
/// The request layer of the SFTP client library, used directly for the requests whose public counterparts
/// first resolve the path on the server.
/// </summary>
/// <remarks>
/// <para>
/// The library's public file operations ask the server for the canonical form of every path before they act
/// on it. On servers whose canonical form resolves symbolic links, deleting or renaming a link through those
/// operations would delete or rename the link's target instead. The provider therefore sends plain SFTP
/// requests (lstat, remove, rmdir, mkdir, rename, setstat, open, write, readdir, statvfs) for exactly the path
/// it means, through the library's own request layer. That layer is not public API: it is bound by name once
/// per process against the pinned library version, and a mismatch fails every connect with a clear message
/// instead of silently changing what a delete or rename touches. A unit test checks the binding.
/// </para>
/// <para>Thread-safe: the underlying session multiplexes concurrent requests.</para>
/// </remarks>
internal sealed class SftpRawSession
{
    private static readonly Lazy<Binding> SharedBinding = new(Binding.Create, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly object _session;
    private readonly Binding _binding;
    private readonly IReadOnlyDictionary<string, string>? _extensions;

    private SftpRawSession(object session, Binding binding)
    {
        _session = session;
        _binding = binding;
        if (binding.ExtensionsField?.GetValue(session) is IDictionary<string, string> extensions)
        {
            _extensions = new Dictionary<string, string>(extensions, StringComparer.Ordinal);
        }
    }

    /// <summary>Whether the binding against the client library succeeded; throws with the reason otherwise.</summary>
    /// <exception cref="InvalidOperationException">The library does not have the members the provider needs.</exception>
    public static void EnsureAvailable() => _ = SharedBinding.Value;

    /// <summary>Attaches to the SFTP session of a connected client.</summary>
    /// <exception cref="InvalidOperationException">The library does not match, or the client has no open session.</exception>
    public static SftpRawSession Attach(SftpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        Binding binding = SharedBinding.Value;
        object session = binding.SessionProperty.GetValue(client)
            ?? throw new InvalidOperationException("The SFTP subsystem of the connection is not open.");
        return new SftpRawSession(session, binding);
    }

    /// <summary>
    /// The extensions the server announced in its version message, by name; <c>null</c> when the library did
    /// not expose them (the provider then probes).
    /// </summary>
    public IReadOnlyDictionary<string, string>? Extensions => _extensions;

    /// <summary>Whether the server announced the extension; <c>null</c> when unknown.</summary>
    public bool? Announces(string extension) => _extensions is null ? null : _extensions.ContainsKey(extension);

    public Task<SftpFileAttributes> LStatAsync(string path, CancellationToken cancellationToken) =>
        Invoke<Task<SftpFileAttributes>>(_binding.LStatAsync, path, cancellationToken);

    public Task<SftpFileAttributes> FStatAsync(byte[] handle, CancellationToken cancellationToken) =>
        Invoke<Task<SftpFileAttributes>>(_binding.FStatAsync, handle, cancellationToken);

    public Task RemoveAsync(string path, CancellationToken cancellationToken) =>
        Invoke<Task>(_binding.RemoveAsync, path, cancellationToken);

    public Task RemoveDirectoryAsync(string path, CancellationToken cancellationToken) =>
        Invoke<Task>(_binding.RmDirAsync, path, cancellationToken);

    public Task MakeDirectoryAsync(string path, CancellationToken cancellationToken) =>
        Invoke<Task>(_binding.MkDirAsync, path, cancellationToken);

    /// <summary>The plain SSH_FXP_RENAME of protocol version 3: never replaces an existing target on conforming servers.</summary>
    public Task RenameAsync(string oldPath, string newPath, CancellationToken cancellationToken) =>
        Invoke<Task>(_binding.RenameAsync, oldPath, newPath, cancellationToken);

    /// <summary>The posix-rename@openssh.com extension: replaces an existing file atomically. Blocking.</summary>
    public void PosixRename(string oldPath, string newPath) =>
        Invoke<object?>(_binding.PosixRename, oldPath, newPath);

    /// <summary>SSH_FXP_SETSTAT with the attributes whose values changed since they were read. Blocking.</summary>
    public void SetStat(string path, SftpFileAttributes attributes) =>
        Invoke<object?>(_binding.SetStat, path, attributes);

    public Task<SftpFileSystemInformation> StatVfsAsync(string path, CancellationToken cancellationToken) =>
        Invoke<Task<SftpFileSystemInformation>>(_binding.StatVfsAsync, path, cancellationToken);

    public Task<byte[]> OpenDirectoryAsync(string path, CancellationToken cancellationToken) =>
        Invoke<Task<byte[]>>(_binding.OpenDirAsync, path, cancellationToken);

    /// <summary>One batch of directory entries; an empty array at the end of the directory.</summary>
    public async Task<KeyValuePair<string, SftpFileAttributes>[]> ReadDirectoryAsync(byte[] handle, CancellationToken cancellationToken) =>
        await Invoke<Task<KeyValuePair<string, SftpFileAttributes>[]>>(_binding.ReadDirAsync, handle, cancellationToken).ConfigureAwait(false) ?? [];

    public Task CloseAsync(byte[] handle, CancellationToken cancellationToken) =>
        Invoke<Task>(_binding.CloseAsync, handle, cancellationToken);

    /// <summary>Opens a file with the given SSH_FXF_* flags and returns its handle.</summary>
    public Task<byte[]> OpenAsync(string path, OpenFlags flags, CancellationToken cancellationToken) =>
        Invoke<Task<byte[]>>(_binding.OpenAsync, path, Enum.ToObject(_binding.FlagsType, (int)flags), cancellationToken);

    /// <summary>Writes <paramref name="length"/> bytes of <paramref name="data"/> at <paramref name="offset"/> of the file.</summary>
    public Task WriteAsync(byte[] handle, long offset, byte[] data, int length, CancellationToken cancellationToken) =>
        Invoke<Task>(_binding.WriteAsync, handle, (ulong)offset, data, 0, length, cancellationToken);

    /// <summary>The largest write payload that fits one packet of the channel, at most <paramref name="wanted"/>.</summary>
    public int OptimalWriteLength(int wanted, byte[] handle) =>
        checked((int)Invoke<uint>(_binding.OptimalWriteLength, (uint)wanted, handle));

    private T Invoke<T>(MethodInfo method, params object?[] arguments) =>
        (T)method.Invoke(_session, BindingFlags.DoNotWrapExceptions, binder: null, arguments, CultureInfo.InvariantCulture)!;

    /// <summary>SSH_FXF_* open flags of protocol version 3.</summary>
    [Flags]
    public enum OpenFlags
    {
        Read = 0x01,
        Write = 0x02,
        Append = 0x04,
        Create = 0x08,
        Truncate = 0x10,
        Exclusive = 0x20,
    }

    private sealed class Binding
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public required PropertyInfo SessionProperty { get; init; }

        public required Type FlagsType { get; init; }

        public required FieldInfo? ExtensionsField { get; init; }

        public required MethodInfo LStatAsync { get; init; }

        public required MethodInfo FStatAsync { get; init; }

        public required MethodInfo RemoveAsync { get; init; }

        public required MethodInfo RmDirAsync { get; init; }

        public required MethodInfo MkDirAsync { get; init; }

        public required MethodInfo RenameAsync { get; init; }

        public required MethodInfo PosixRename { get; init; }

        public required MethodInfo SetStat { get; init; }

        public required MethodInfo StatVfsAsync { get; init; }

        public required MethodInfo OpenDirAsync { get; init; }

        public required MethodInfo ReadDirAsync { get; init; }

        public required MethodInfo CloseAsync { get; init; }

        public required MethodInfo OpenAsync { get; init; }

        public required MethodInfo WriteAsync { get; init; }

        public required MethodInfo OptimalWriteLength { get; init; }

        public static Binding Create()
        {
            Assembly library = typeof(SftpClient).Assembly;
            Type session = library.GetType("Renci.SshNet.Sftp.ISftpSession", throwOnError: false)
                ?? throw Mismatch("the SFTP session interface");
            Type flags = library.GetType("Renci.SshNet.Sftp.Flags", throwOnError: false)
                ?? throw Mismatch("the SFTP open flags");
            if (!flags.IsEnum
                || Convert.ToInt32(Enum.Parse(flags, "Read"), CultureInfo.InvariantCulture) != (int)OpenFlags.Read
                || Convert.ToInt32(Enum.Parse(flags, "Write"), CultureInfo.InvariantCulture) != (int)OpenFlags.Write
                || Convert.ToInt32(Enum.Parse(flags, "Truncate"), CultureInfo.InvariantCulture) != (int)OpenFlags.Truncate)
            {
                throw Mismatch("the values of the SFTP open flags");
            }

            PropertyInfo sessionProperty = typeof(SftpClient).GetProperty("SftpSession", Instance)
                ?? throw Mismatch("the SFTP session of the client");
            Type? concrete = library.GetType("Renci.SshNet.Sftp.SftpSession", throwOnError: false);
            FieldInfo? extensions = concrete?.GetField("_supportedExtensions", Instance);
            if (extensions is not null && !typeof(IDictionary<string, string>).IsAssignableFrom(extensions.FieldType))
            {
                extensions = null;
            }

            Type ct = typeof(CancellationToken);
            return new Binding
            {
                SessionProperty = sessionProperty,
                FlagsType = flags,
                ExtensionsField = extensions,
                LStatAsync = Find(session, "RequestLStatAsync", typeof(Task<SftpFileAttributes>), typeof(string), ct),
                FStatAsync = Find(session, "RequestFStatAsync", typeof(Task<SftpFileAttributes>), typeof(byte[]), ct),
                RemoveAsync = Find(session, "RequestRemoveAsync", typeof(Task), typeof(string), ct),
                RmDirAsync = Find(session, "RequestRmDirAsync", typeof(Task), typeof(string), ct),
                MkDirAsync = Find(session, "RequestMkDirAsync", typeof(Task), typeof(string), ct),
                RenameAsync = Find(session, "RequestRenameAsync", typeof(Task), typeof(string), typeof(string), ct),
                PosixRename = Find(session, "RequestPosixRename", typeof(void), typeof(string), typeof(string)),
                SetStat = Find(session, "RequestSetStat", typeof(void), typeof(string), typeof(SftpFileAttributes)),
                StatVfsAsync = Find(session, "RequestStatVfsAsync", typeof(Task<SftpFileSystemInformation>), typeof(string), ct),
                OpenDirAsync = Find(session, "RequestOpenDirAsync", typeof(Task<byte[]>), typeof(string), ct),
                ReadDirAsync = Find(session, "RequestReadDirAsync", typeof(Task<KeyValuePair<string, SftpFileAttributes>[]>), typeof(byte[]), ct),
                CloseAsync = Find(session, "RequestCloseAsync", typeof(Task), typeof(byte[]), ct),
                OpenAsync = Find(session, "RequestOpenAsync", typeof(Task<byte[]>), typeof(string), flags, ct),
                WriteAsync = Find(session, "RequestWriteAsync", typeof(Task), typeof(byte[]), typeof(ulong), typeof(byte[]), typeof(int), typeof(int), ct),
                OptimalWriteLength = Find(session, "CalculateOptimalWriteLength", typeof(uint), typeof(uint), typeof(byte[])),
            };
        }

        private static MethodInfo Find(Type type, string name, Type returnType, params Type[] parameters)
        {
            MethodInfo method = type.GetMethod(name, Instance, binder: null, parameters, modifiers: null)
                ?? throw Mismatch($"the request '{name}'");
            if (method.ReturnType != returnType)
            {
                throw Mismatch($"the result of the request '{name}'");
            }

            return method;
        }

        private static InvalidOperationException Mismatch(string what) =>
            new($"The SSH client library ({typeof(SftpClient).Assembly.GetName().Version}) does not provide {what} that the SFTP provider was built against.");
    }
}
