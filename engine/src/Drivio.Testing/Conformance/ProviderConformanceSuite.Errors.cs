using Drivio.Core.Storage;
using Xunit;

namespace Drivio.Testing.Conformance;

public abstract partial class ProviderConformanceSuite
{
    /// <summary>Every <see cref="StorageErrorKind"/>, as theory data.</summary>
    public static TheoryData<StorageErrorKind> AllErrorKinds
    {
        get
        {
            var data = new TheoryData<StorageErrorKind>();
            foreach (StorageErrorKind kind in Enum.GetValues<StorageErrorKind>())
            {
                data.Add(kind);
            }

            return data;
        }
    }

    /// <summary>The calls whose cancellation the suite checks, as theory data.</summary>
    public static TheoryData<string> CancellableCalls { get; } = new()
    {
        nameof(IStorageProvider.ConnectAsync),
        nameof(IStorageProvider.GetRootAsync),
        nameof(IStorageProvider.TryGetItemAsync),
        nameof(IStorageProvider.TryGetChildAsync),
        nameof(IStorageProvider.ListChildrenAsync),
        nameof(IStorageProvider.OpenReadAsync),
        nameof(IStorageProvider.UploadAsync),
        nameof(IStorageProvider.CreateFolderAsync),
        nameof(IStorageProvider.MoveAsync),
        nameof(IStorageProvider.DeleteAsync),
        nameof(IStorageProvider.BeginUploadAsync),
        nameof(IStorageProvider.ResumeUploadAsync),
        nameof(IStorageProvider.CopyAsync),
        nameof(IStorageProvider.SetTimesAsync),
        nameof(IStorageProvider.GetSpaceAsync),
        nameof(IStorageProvider.GetAccountAsync),
        nameof(IChangeFeed.GetCurrentCursorAsync),
        nameof(IChangeFeed.GetChangesAsync),
        nameof(IChangeFeed.WaitForChangesAsync),
    };

    /// <summary>
    /// A failure of every kind the backend can raise is reported as a <see cref="StorageException"/> of
    /// exactly that kind. A declared kind without a scenario fails the test; an undeclared kind without one
    /// is skipped visibly.
    /// </summary>
    /// <param name="kind">The kind.</param>
    /// <returns>A task.</returns>
    [SkippableTheory]
    [MemberData(nameof(AllErrorKinds), MemberType = typeof(ProviderConformanceSuite))]
    public async Task Every_error_kind_the_backend_can_raise_is_reported_with_that_kind(StorageErrorKind kind)
    {
        var scenarios = new Dictionary<StorageErrorKind, ProviderErrorScenario>();
        AddBuiltInScenarios(scenarios);
        ConfigureErrorScenarios(scenarios);
        bool declared = Description.ErrorKinds.Contains(kind);
        if (!scenarios.TryGetValue(kind, out ProviderErrorScenario? scenario))
        {
            Assert.False(declared, $"The backend declares that it raises {kind}, but no scenario provokes it; add one in ConfigureErrorScenarios.");
            TestSkip.Now($"The backend does not declare {kind} and has no scenario for it.");
        }

        ConformanceWorkspace work = await StartAsync();
        StorageException failure = await ExpectFailureAsync(kind, () => scenario(work.Provider, work.Folder, Cancellation));
        Assert.False(string.IsNullOrWhiteSpace(failure.Message));
        if (failure.RetryAfter is { } retryAfter)
        {
            Assert.True(retryAfter >= TimeSpan.Zero);
        }

        if (kind == StorageErrorKind.InvalidConfiguration)
        {
            Assert.False(string.IsNullOrEmpty(failure.SettingKey), "An invalid-configuration failure names the setting at fault.");
        }

        StorageError snapshot = failure.ToError();
        Assert.Equal(kind, snapshot.Kind);
        Assert.Equal(kind, snapshot.ToException().Kind);

        // The provider stays usable after the failure.
        Assert.NotNull(await work.Provider.TryGetItemAsync(work.Folder.Id, Cancellation));
    }

    /// <summary>Every call ends with <see cref="OperationCanceledException"/> when its token is already cancelled.</summary>
    /// <param name="call">The member, by name.</param>
    /// <returns>A task.</returns>
    [SkippableTheory]
    [MemberData(nameof(CancellableCalls), MemberType = typeof(ProviderConformanceSuite))]
    public async Task Every_call_honours_a_cancelled_token(string call)
    {
        ProviderCapabilities caps = Description.Capabilities;
        switch (call)
        {
            case nameof(IStorageProvider.BeginUploadAsync):
                RequireCapability(ProviderCapabilities.UploadSessions);
                break;
            case nameof(IStorageProvider.ResumeUploadAsync):
                RequireCapability(ProviderCapabilities.PersistentUploadSession);
                break;
            case nameof(IStorageProvider.CopyAsync):
                RequireCapability(ProviderCapabilities.ServerSideCopy);
                break;
            case nameof(IStorageProvider.SetTimesAsync):
                TestSkip.Unless(
                    caps.HasFlag(ProviderCapabilities.SetModifiedTime) || caps.HasFlag(ProviderCapabilities.SetCreatedTime),
                    "The backend cannot set times.");
                break;
            case nameof(IStorageProvider.GetSpaceAsync):
                RequireCapability(ProviderCapabilities.SpaceInfo);
                break;
            case nameof(IStorageProvider.GetAccountAsync):
                RequireCapability(ProviderCapabilities.AccountInfo);
                break;
            case nameof(IChangeFeed.GetCurrentCursorAsync) or nameof(IChangeFeed.GetChangesAsync) or nameof(IChangeFeed.WaitForChangesAsync):
                RequireCapability(ProviderCapabilities.ChangeFeed);
                break;
        }

        ConformanceWorkspace work = await StartAsync();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "cancel.txt", [1, 2, 3]);
        IStorageProvider provider = work.Provider;
        string cursor = provider.Changes is { } feed ? await feed.GetCurrentCursorAsync(Cancellation) : string.Empty;
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        CancellationToken token = canceled.Token;

        Func<Task> action = call switch
        {
            nameof(IStorageProvider.ConnectAsync) => () => provider.ConnectAsync(token),
            nameof(IStorageProvider.GetRootAsync) => async () => await provider.GetRootAsync(token),
            nameof(IStorageProvider.TryGetItemAsync) => async () => await provider.TryGetItemAsync(file.Id, token),
            nameof(IStorageProvider.TryGetChildAsync) => async () => await provider.TryGetChildAsync(work.Folder.Id, "cancel.txt", token),
            nameof(IStorageProvider.ListChildrenAsync) => async () =>
            {
                await foreach (ItemPage page in provider.ListChildrenAsync(work.Folder.Id, null, token))
                {
                    Assert.Fail("A cancelled listing delivered a page of " + page.Items.Count);
                }
            },
            nameof(IStorageProvider.OpenReadAsync) => async () => (await provider.OpenReadAsync(file.Id, 0, null, null, token)).Dispose(),
            nameof(IStorageProvider.UploadAsync) => async () =>
            {
                using var content = new MemoryStream([4, 5, 6]);
                await provider.UploadAsync(UploadTarget.NewChild(work.Folder.Id, "never.txt"), content, 3, null, null, token);
            },
            nameof(IStorageProvider.CreateFolderAsync) => () => provider.CreateFolderAsync(work.Folder.Id, "never", token),
            nameof(IStorageProvider.MoveAsync) => () => provider.MoveAsync(file.Id, work.Folder.Id, "never.txt", null, token),
            nameof(IStorageProvider.DeleteAsync) => () => provider.DeleteAsync(file.Id, null, token),
            nameof(IStorageProvider.BeginUploadAsync) => async () =>
                await (await provider.BeginUploadAsync(UploadTarget.NewChild(work.Folder.Id, "never.bin"), 10, null, token)).DisposeAsync(),
            nameof(IStorageProvider.ResumeUploadAsync) => () => provider.ResumeUploadAsync("never", token),
            nameof(IStorageProvider.CopyAsync) => () => provider.CopyAsync(file.Id, work.Folder.Id, "never.txt", null, token),
            nameof(IStorageProvider.SetTimesAsync) => () => provider.SetTimesAsync(
                file.Id,
                caps.HasFlag(ProviderCapabilities.SetModifiedTime) ? DateTimeOffset.UnixEpoch : null,
                caps.HasFlag(ProviderCapabilities.SetCreatedTime) ? DateTimeOffset.UnixEpoch : null,
                token),
            nameof(IStorageProvider.GetSpaceAsync) => () => provider.GetSpaceAsync(token),
            nameof(IStorageProvider.GetAccountAsync) => () => provider.GetAccountAsync(token),
            nameof(IChangeFeed.GetCurrentCursorAsync) => () => provider.Changes!.GetCurrentCursorAsync(token),
            nameof(IChangeFeed.GetChangesAsync) => () => provider.Changes!.GetChangesAsync(cursor, token),
            nameof(IChangeFeed.WaitForChangesAsync) => () => provider.Changes!.WaitForChangesAsync(cursor, TimeSpan.FromSeconds(30), token),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, "Unknown call."),
        };

        await ExpectCanceledAsync(action);

        // Nothing happened: the file is still there under its name, nothing new appeared.
        List<StorageItem> items = await ListAllAsync(provider, work.Folder.Id);
        Assert.Equal(["cancel.txt"], items.Select(item => item.Name));
        Assert.Equal([1, 2, 3], await ReadBytesAsync(provider, items[0].Id));
    }

    /// <summary>An upload cancelled while its content is being sent ends as cancelled and leaves no file under the target name.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task An_upload_cancelled_in_the_middle_leaves_no_file()
    {
        ConformanceWorkspace work = await StartAsync();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        long length = 256 * 1024;
        using var content = new CancelAfterStream(ConformanceContent.OpenRead(length, 99), 64 * 1024, cancel);
        await ExpectCanceledAsync(() => work.Provider.UploadAsync(UploadTarget.NewChild(work.Folder.Id, "half.bin"), content, length, null, null, cancel.Token));
        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "half.bin", Cancellation));
    }

    /// <summary>A read cancelled while the stream is being read ends as cancelled; the provider stays usable.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task A_read_cancelled_in_the_middle_ends_as_cancelled()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "long-read.bin", ConformanceContent.Create(200_000, 98));
        Stream stream = await work.Provider.OpenReadAsync(file.Id, 0, null, null, Cancellation);
        await using (stream)
        {
            byte[] buffer = new byte[1024];
            Assert.True(await stream.ReadAsync(buffer, Cancellation) > 0);
            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync();
            await ExpectCanceledAsync(async () => await stream.ReadExactlyAsync(buffer, canceled.Token));
        }

        Assert.Equal(200_000, (await ReadBytesAsync(work.Provider, file.Id)).Length);
    }

    private void AddBuiltInScenarios(Dictionary<StorageErrorKind, ProviderErrorScenario> scenarios)
    {
        ProviderCapabilities caps = Description.Capabilities;
        scenarios[StorageErrorKind.NotFound] = async (provider, folder, token) =>
        {
            StorageItem file = await UploadBytesAsync(provider, folder.Id, "deleted.txt", [1]);
            await provider.DeleteAsync(file.Id, null, token);
            (await provider.OpenReadAsync(file.Id, 0, null, null, token)).Dispose();
        };
        scenarios[StorageErrorKind.AlreadyExists] = async (provider, folder, token) =>
        {
            await provider.CreateFolderAsync(folder.Id, "twice", token);
            await provider.CreateFolderAsync(folder.Id, "twice", token);
        };
        scenarios[StorageErrorKind.AccessDenied] = async (provider, _, token) =>
        {
            StorageItem root = await provider.GetRootAsync(token);
            await provider.DeleteAsync(root.Id, null, token);
        };
        scenarios[StorageErrorKind.Conflict] = async (provider, folder, token) =>
        {
            StorageItem outer = await provider.CreateFolderAsync(folder.Id, "outer", token);
            StorageItem inner = await provider.CreateFolderAsync(outer.Id, "inner", token);
            await provider.MoveAsync(outer.Id, inner.Id, "outer", null, token);
        };
        scenarios[StorageErrorKind.NotEmpty] = async (provider, folder, token) =>
        {
            StorageItem full = await provider.CreateFolderAsync(folder.Id, "full", token);
            await UploadBytesAsync(provider, full.Id, "child.txt", [1]);
            await provider.DeleteAsync(full.Id, null, token);
        };
        scenarios[StorageErrorKind.WrongItemType] = async (provider, folder, token) =>
        {
            StorageItem file = await UploadBytesAsync(provider, folder.Id, "not-a-folder.txt", [1]);
            await foreach (ItemPage page in provider.ListChildrenAsync(file.Id, null, token))
            {
                Assert.Fail("A file was listed like a folder: " + page.Items.Count);
            }
        };

        if (!caps.HasFlag(ProviderCapabilities.ServerSideCopy))
        {
            scenarios[StorageErrorKind.NotSupported] = async (provider, folder, token) =>
            {
                StorageItem file = await UploadBytesAsync(provider, folder.Id, "uncopyable.txt", [1]);
                await provider.CopyAsync(file.Id, folder.Id, "copy.txt", null, token);
            };
        }
        else if (!caps.HasFlag(ProviderCapabilities.UploadSessions))
        {
            scenarios[StorageErrorKind.NotSupported] = async (provider, folder, token) =>
                await (await provider.BeginUploadAsync(UploadTarget.NewChild(folder.Id, "session.bin"), 1, null, token)).DisposeAsync();
        }
        else if (!caps.HasFlag(ProviderCapabilities.Trash))
        {
            scenarios[StorageErrorKind.NotSupported] = async (provider, folder, token) =>
            {
                StorageItem file = await UploadBytesAsync(provider, folder.Id, "no-trash.txt", [1]);
                await provider.DeleteAsync(file.Id, new DeleteOptions { Mode = DeleteMode.Trash }, token);
            };
        }

        if (caps.HasFlag(ProviderCapabilities.ConditionalWrite))
        {
            scenarios[StorageErrorKind.Conflict] = async (provider, folder, token) =>
            {
                StorageItem file = await UploadBytesAsync(provider, folder.Id, "versioned.txt", [1]);
                await UploadBytesAsync(provider, folder.Id, "versioned.txt", [2]);
                await provider.DeleteAsync(file.Id, new DeleteOptions { IfVersion = file.Version }, token);
            };
        }
    }

    /// <summary>A stream that cancels a token once a number of bytes were read from it.</summary>
    private sealed class CancelAfterStream(Stream inner, long cancelAfter, CancellationTokenSource cancel) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            Count(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Count(read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void Count(int read)
        {
            _read += read;
            if (_read >= cancelAfter)
            {
                cancel.Cancel();
            }
        }
    }
}
