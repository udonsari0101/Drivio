using System.Security.Cryptography;
using Drivio.Core.Storage;
using Xunit;

namespace Drivio.Testing.Conformance;

public abstract partial class ProviderConformanceSuite
{
    // ------------------------------------------------------------------ connect

    /// <summary>Connecting succeeds, is idempotent, and reports the capabilities the backend is described with and a root folder.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Connect_reports_the_described_capabilities_and_a_root_folder()
    {
        IStorageProvider provider = await ConnectProviderAsync();
        ProviderInfo info = provider.Info;
        Assert.False(string.IsNullOrWhiteSpace(info.Family));
        ProviderCapabilities expected = Description.Capabilities;
        if (Description.CapabilitiesAreExact)
        {
            Assert.True(
                info.Capabilities == expected,
                $"Missing: {expected & ~info.Capabilities}; unexpected: {info.Capabilities & ~expected}.");
        }
        else
        {
            Assert.True((info.Capabilities & expected) == expected, $"Missing: {expected & ~info.Capabilities}.");
        }

        Assert.True(info.Limits.MaxConcurrency >= 1);
        Assert.True(info.Limits.MaxListPageSize >= 1);
        Assert.True(info.Limits.MinPartSize >= 1 && info.Limits.PartAlignment >= 1);
        Assert.Equal(info.Can(ProviderCapabilities.ContentHash), info.ContentHashAlgorithms.Count > 0);
        if (!info.Can(ProviderCapabilities.ParallelParts))
        {
            Assert.Equal(1, info.Limits.MaxParallelParts);
        }

        await provider.ConnectAsync(Cancellation);
        StorageItem root = await provider.GetRootAsync(Cancellation);
        Assert.Equal(ItemKind.Folder, root.Kind);
        Assert.Null(root.ParentId);
        Assert.False(root.Id.IsEmpty);
    }

    /// <summary>A feature interface is offered exactly when its capability flag is set.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Features_are_offered_exactly_when_their_flag_is_set()
    {
        IStorageProvider provider = await ConnectProviderAsync();
        ProviderInfo info = provider.Info;
        Assert.Equal(info.Can(ProviderCapabilities.Trash), provider.GetFeature<ITrashOperations>() is not null);
        Assert.Equal(info.Can(ProviderCapabilities.Revisions), provider.GetFeature<IRevisionOperations>() is not null);
        Assert.Equal(
            info.Can(ProviderCapabilities.ShareLinks) || info.Can(ProviderCapabilities.WebLinks),
            provider.GetFeature<IShareLinkOperations>() is not null);
        Assert.Equal(info.Can(ProviderCapabilities.Locking), provider.GetFeature<IFileLockOperations>() is not null);
        Assert.Equal(info.Can(ProviderCapabilities.CheckOut), provider.GetFeature<ICheckOutOperations>() is not null);
        Assert.Equal(info.Can(ProviderCapabilities.BulkOperations), provider.GetFeature<IBulkOperations>() is not null);
        Assert.Equal(info.Can(ProviderCapabilities.Thumbnails), provider.GetFeature<IThumbnailSource>() is not null);
        Assert.Equal(info.Can(ProviderCapabilities.CustomCommands), provider.GetFeature<ICustomCommands>() is not null);
        Assert.Equal(info.Can(ProviderCapabilities.ChangeFeed), provider.Changes is not null);
    }

    /// <summary>After disposal every call fails with <see cref="ObjectDisposedException"/>.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task A_disposed_provider_refuses_every_call()
    {
        IStorageProvider provider = await CreateProviderAsync(Cancellation);
        await provider.ConnectAsync(Cancellation);
        StorageItem root = await provider.GetRootAsync(Cancellation);
        await provider.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await provider.GetRootAsync(Cancellation));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await provider.TryGetItemAsync(root.Id, Cancellation));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
        {
            await foreach (ItemPage page in provider.ListChildrenAsync(root.Id, null, Cancellation))
            {
                Assert.Fail("A disposed provider listed a page: " + page.Items.Count);
            }
        });
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.CreateFolderAsync(root.Id, UniqueName("disposed"), Cancellation));
    }

    // ------------------------------------------------------------------ list

    /// <summary>An empty folder lists as no page or one empty page.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Listing_an_empty_folder_yields_nothing()
    {
        ConformanceWorkspace work = await StartAsync();
        int pages = 0;
        await foreach (ItemPage page in work.Provider.ListChildrenAsync(work.Folder.Id, null, Cancellation))
        {
            pages++;
            Assert.Empty(page.Items);
            Assert.Null(page.ContinuationToken);
        }

        Assert.True(pages <= 1, $"An empty folder gave {pages} pages.");
    }

    /// <summary>Pages never exceed the requested size, every entry comes exactly once, and a continuation token resumes after its page.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Listing_pages_respect_the_page_size_and_resume_from_a_token()
    {
        ConformanceWorkspace work = await StartAsync();
        const int Count = 25;
        const int PageSize = 10;
        for (int i = 0; i < Count; i++)
        {
            await UploadBytesAsync(work.Provider, work.Folder.Id, $"file-{i:D2}.bin", [(byte)i]);
        }

        var options = new ListOptions { PageSize = PageSize };
        var pages = new List<ItemPage>();
        await foreach (ItemPage page in work.Provider.ListChildrenAsync(work.Folder.Id, options, Cancellation))
        {
            Assert.True(page.Items.Count <= PageSize, $"A page of {page.Items.Count} entries exceeds the requested {PageSize}.");
            pages.Add(page);
        }

        List<string> names = [.. pages.SelectMany(page => page.Items).Select(item => item.Name)];
        Assert.Equal(Count, names.Count);
        Assert.Equal(Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.All(pages.SelectMany(page => page.Items), item => Assert.Equal(ItemKind.File, item.Kind));

        ItemPage? withToken = pages.FirstOrDefault(page => page.ContinuationToken is not null);
        if (withToken is not null)
        {
            int index = pages.IndexOf(withToken);
            var seen = new HashSet<string>(pages.Take(index + 1).SelectMany(page => page.Items).Select(item => item.Name), StringComparer.Ordinal);
            List<StorageItem> rest = await ListAllAsync(work.Provider, work.Folder.Id, options with { ContinuationToken = withToken.ContinuationToken });
            Assert.Equal(Count - seen.Count, rest.Count);
            Assert.All(rest, item => Assert.DoesNotContain(item.Name, seen));
        }
    }

    /// <summary>A large folder (5,000 entries by default) lists every entry exactly once.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Listing_a_large_folder_returns_every_entry_once()
    {
        ConformanceWorkspace work = await StartAsync();
        int count = Description.LargeFolderEntryCount;
        TestSkip.When(count <= 0, "The backend description sets no large-folder size.");
        int parallelism = Math.Max(1, Math.Min(8, work.Provider.Info.Limits.MaxConcurrency));
        await Parallel.ForEachAsync(
            Enumerable.Range(0, count),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = Cancellation },
            async (i, _) => await UploadBytesAsync(work.Provider, work.Folder.Id, $"entry-{i:D5}.txt", [(byte)(i % 251)]));

        int pageSize = work.Provider.Info.Limits.MaxListPageSize;
        List<StorageItem> items = await ListAllAsync(work.Provider, work.Folder.Id, new ListOptions { PageSize = pageSize });
        Assert.Equal(count, items.Count);
        Assert.Equal(count, items.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(count, items.Select(item => item.Id).Distinct().Count());
    }

    /// <summary>A folders-only listing returns the folders and nothing else.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Listing_folders_only_returns_only_folders()
    {
        ConformanceWorkspace work = await StartAsync();
        await work.Provider.CreateFolderAsync(work.Folder.Id, "sub-a", Cancellation);
        await work.Provider.CreateFolderAsync(work.Folder.Id, "sub-b", Cancellation);
        await UploadBytesAsync(work.Provider, work.Folder.Id, "file.txt", [1, 2, 3]);

        List<StorageItem> folders = await ListAllAsync(work.Provider, work.Folder.Id, new ListOptions { FoldersOnly = true });
        Assert.Equal(["sub-a", "sub-b"], folders.Select(item => item.Name).Order(StringComparer.Ordinal));
        Assert.All(folders, item => Assert.Equal(ItemKind.Folder, item.Kind));
    }

    // ------------------------------------------------------------------ stat

    /// <summary>An item is found by handle and by name, with its kind, size and parent.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Stat_finds_an_item_by_handle_and_by_name()
    {
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(777, seed: 3);
        StorageItem uploaded = await UploadBytesAsync(work.Provider, work.Folder.Id, "stat.bin", content);
        Assert.Equal("stat.bin", uploaded.Name);
        Assert.Equal(ItemKind.File, uploaded.Kind);
        Assert.Equal(content.LongLength, uploaded.Size);

        StorageItem? byId = await work.Provider.TryGetItemAsync(uploaded.Id, Cancellation);
        Assert.NotNull(byId);
        Assert.Equal(uploaded.Id, byId.Id);
        Assert.Equal("stat.bin", byId.Name);
        Assert.Equal(ItemKind.File, byId.Kind);
        Assert.Equal(content.LongLength, byId.Size);
        if (byId.ParentId is { } parent)
        {
            Assert.Equal(work.Folder.Id, parent);
        }

        StorageItem? byName = await work.Provider.TryGetChildAsync(work.Folder.Id, "stat.bin", Cancellation);
        Assert.NotNull(byName);
        Assert.Equal(uploaded.Id, byName.Id);

        StorageItem? folder = await work.Provider.TryGetItemAsync(work.Folder.Id, Cancellation);
        Assert.NotNull(folder);
        Assert.Equal(ItemKind.Folder, folder.Kind);
    }

    /// <summary>Looking up something that does not exist returns null instead of failing.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Stat_of_a_missing_item_returns_null()
    {
        ConformanceWorkspace work = await StartAsync();
        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "missing.txt", Cancellation));

        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "gone.txt", [1]);
        await work.Provider.DeleteAsync(file.Id, null, Cancellation);
        Assert.Null(await work.Provider.TryGetItemAsync(file.Id, Cancellation));
        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "gone.txt", Cancellation));
    }

    /// <summary>Names are matched as the store matches them: exactly on case-sensitive stores, without regard to case otherwise.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Names_are_matched_with_the_store_case_rule()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem lower = await UploadBytesAsync(work.Provider, work.Folder.Id, "case.txt", [1]);
        StorageItem? other = await work.Provider.TryGetChildAsync(work.Folder.Id, "CASE.TXT", Cancellation);
        if (Description.Capabilities.HasFlag(ProviderCapabilities.CaseSensitiveNames))
        {
            Assert.Null(other);
            StorageItem upper = await UploadBytesAsync(work.Provider, work.Folder.Id, "CASE.TXT", [2], new UploadOptions { Conflict = ConflictPolicy.Fail });
            Assert.NotEqual(lower.Id, upper.Id);
            Assert.Equal(2, (await ListAllAsync(work.Provider, work.Folder.Id)).Count);
        }
        else
        {
            Assert.NotNull(other);
            Assert.Equal(lower.Id, other.Id);
            await ExpectFailureAsync(
                StorageErrorKind.AlreadyExists,
                () => UploadBytesAsync(work.Provider, work.Folder.Id, "CASE.TXT", [2], new UploadOptions { Conflict = ConflictPolicy.Fail }));
        }
    }

    // ------------------------------------------------------------------ read

    /// <summary>Ranged reads at the start, in the middle and at the end deliver exactly the requested bytes; a read past the end is empty.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Ranged_reads_at_start_middle_and_end_deliver_the_requested_bytes()
    {
        RequireCapability(ProviderCapabilities.RangedRead);
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(300_000, seed: 11);
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "ranges.bin", content);

        Assert.Equal(content.AsSpan(0, 4096).ToArray(), await ReadBytesAsync(work.Provider, file.Id, 0, 4096));
        Assert.Equal(content.AsSpan(150_000, 10_000).ToArray(), await ReadBytesAsync(work.Provider, file.Id, 150_000, 10_000));
        Assert.Equal(content.AsSpan(299_000).ToArray(), await ReadBytesAsync(work.Provider, file.Id, 299_000, null));
        Assert.Equal(content.AsSpan(299_900).ToArray(), await ReadBytesAsync(work.Provider, file.Id, 299_900, 5_000));
        Assert.Empty(await ReadBytesAsync(work.Provider, file.Id, 300_000, 100));
        Assert.Empty(await ReadBytesAsync(work.Provider, file.Id, 400_000, null));
        Assert.Equal(content, await ReadBytesAsync(work.Provider, file.Id));
    }

    /// <summary>Without ranged reads only reads from the start are accepted.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Reads_without_range_support_start_at_zero_only()
    {
        TestSkip.When(Description.Capabilities.HasFlag(ProviderCapabilities.RangedRead), "The backend supports ranged reads.");
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(10_000, seed: 12);
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "whole.bin", content);
        Assert.Equal(content, await ReadBytesAsync(work.Provider, file.Id));
        await ExpectFailureAsync(StorageErrorKind.NotSupported, () => ReadBytesAsync(work.Provider, file.Id, 5_000, null));
    }

    /// <summary>Reading a folder fails as a wrong item type.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Reading_a_folder_fails_as_wrong_item_type()
    {
        ConformanceWorkspace work = await StartAsync();
        await ExpectFailureAsync(StorageErrorKind.WrongItemType, () => ReadBytesAsync(work.Provider, work.Folder.Id));
    }

    // ------------------------------------------------------------------ upload

    /// <summary>An empty file is stored where the store can hold one, and refused as not supported where it cannot.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Uploading_zero_bytes_stores_an_empty_file_or_is_refused_as_not_supported()
    {
        ConformanceWorkspace work = await StartAsync();
        if (Description.Capabilities.HasFlag(ProviderCapabilities.EmptyFiles))
        {
            StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "empty.txt", []);
            Assert.Equal(0, file.Size);
            Assert.Empty(await ReadBytesAsync(work.Provider, file.Id));
            Assert.Equal(0, (await work.Provider.TryGetItemAsync(file.Id, Cancellation))?.Size);
        }
        else
        {
            await ExpectFailureAsync(StorageErrorKind.NotSupported, () => UploadBytesAsync(work.Provider, work.Folder.Id, "empty.txt", []));
            Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "empty.txt", Cancellation));
        }
    }

    /// <summary>One KiB uploads in one call and reads back unchanged.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Uploading_one_kib_reads_back_unchanged()
    {
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(1024, seed: 21);
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "one-kib.bin", content);
        Assert.Equal(1024, file.Size);
        Assert.Equal(content, await ReadBytesAsync(work.Provider, file.Id));
    }

    /// <summary>A large file (100 MiB by default) uploads - through a session where the store has them - and reads back unchanged.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Uploading_a_large_file_reads_back_unchanged()
    {
        ConformanceWorkspace work = await StartAsync();
        long length = Description.LargeFileSize;
        TestSkip.When(length <= 0, "The backend description sets no large-file size.");
        ProviderInfo info = work.Provider.Info;
        bool oneCallPossible = info.Limits.MaxSimpleUploadSize is not { } maxSimple || length <= maxSimple;
        Assert.True(
            oneCallPossible || info.Can(ProviderCapabilities.UploadSessions),
            "The file exceeds the one-shot limit and the provider has no upload sessions.");

        StorageItem file = await UploadGeneratedAsync(work.Provider, UploadTarget.NewChild(work.Folder.Id, "large.bin"), length, seed: 31);
        Assert.Equal(length, file.Size);
        (long readLength, byte[] hash) = await ReadHashAsync(work.Provider, file.Id);
        Assert.Equal(length, readLength);
        Assert.Equal(ConformanceContent.Hash(length, 31), hash);
    }

    /// <summary>New content replaces the content of an existing file, which keeps its name and place.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Uploading_to_an_existing_file_replaces_its_content()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem first = await UploadBytesAsync(work.Provider, work.Folder.Id, "replace.bin", ConformanceContent.Create(2000, 41));
        byte[] second = ConformanceContent.Create(1500, 42);
        using (var stream = new MemoryStream(second))
        {
            StorageItem replaced = await work.Provider.UploadAsync(UploadTarget.Replace(first.Id), stream, second.LongLength, null, null, Cancellation);
            Assert.Equal("replace.bin", replaced.Name);
            Assert.Equal(1500, replaced.Size);
            Assert.Equal(second, await ReadBytesAsync(work.Provider, replaced.Id));
        }

        Assert.Single(await ListAllAsync(work.Provider, work.Folder.Id));
    }

    /// <summary>The conflict rules of an upload: fail leaves the file alone, rename keeps both, replace overwrites.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Upload_conflict_rules_fail_rename_and_replace()
    {
        ConformanceWorkspace work = await StartAsync();
        byte[] original = [1, 2, 3];
        StorageItem existing = await UploadBytesAsync(work.Provider, work.Folder.Id, "conflict.txt", original);

        await ExpectFailureAsync(
            StorageErrorKind.AlreadyExists,
            () => UploadBytesAsync(work.Provider, work.Folder.Id, "conflict.txt", [9], new UploadOptions { Conflict = ConflictPolicy.Fail }));
        Assert.Equal(original, await ReadBytesAsync(work.Provider, existing.Id));

        StorageItem renamed = await UploadBytesAsync(work.Provider, work.Folder.Id, "conflict.txt", [7, 7], new UploadOptions { Conflict = ConflictPolicy.Rename });
        Assert.NotEqual("conflict.txt", renamed.Name);
        Assert.Equal(2, (await ListAllAsync(work.Provider, work.Folder.Id)).Count);

        StorageItem replaced = await UploadBytesAsync(work.Provider, work.Folder.Id, "conflict.txt", [5, 5, 5, 5], new UploadOptions { Conflict = ConflictPolicy.Replace });
        Assert.Equal("conflict.txt", replaced.Name);
        StorageItem? current = await work.Provider.TryGetChildAsync(work.Folder.Id, "conflict.txt", Cancellation);
        Assert.NotNull(current);
        Assert.Equal([5, 5, 5, 5], await ReadBytesAsync(work.Provider, current.Id));
        Assert.Equal(2, (await ListAllAsync(work.Provider, work.Folder.Id)).Count);
    }

    /// <summary>An upload without a known length works where the store allows it.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Uploading_without_a_known_length_works_where_supported()
    {
        RequireCapability(ProviderCapabilities.UploadUnknownLength);
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(5000, 51);
        using var stream = new MemoryStream(content);
        StorageItem file = await work.Provider.UploadAsync(UploadTarget.NewChild(work.Folder.Id, "unknown.bin"), stream, null, null, null, Cancellation);
        Assert.Equal(content, await ReadBytesAsync(work.Provider, file.Id));
    }

    /// <summary>The progress of an upload is cumulative and ends at the length.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Upload_progress_is_cumulative()
    {
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(200_000, 52);
        var reports = new List<long>();
        var progress = new SynchronousProgress<long>(value =>
        {
            lock (reports)
            {
                reports.Add(value);
            }
        });
        using var stream = new MemoryStream(content);
        await work.Provider.UploadAsync(UploadTarget.NewChild(work.Folder.Id, "progress.bin"), stream, content.LongLength, null, progress, Cancellation);
        lock (reports)
        {
            for (int i = 1; i < reports.Count; i++)
            {
                Assert.True(reports[i] >= reports[i - 1], "Progress went backwards.");
            }

            Assert.All(reports, value => Assert.InRange(value, 0, content.LongLength));
        }
    }

    // ------------------------------------------------------------------ folders, rename, move, copy, delete

    /// <summary>A folder is created once; a second create of the same name fails as already existing.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Creating_a_folder_works_once_and_refuses_a_duplicate()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem folder = await work.Provider.CreateFolderAsync(work.Folder.Id, "made", Cancellation);
        Assert.Equal("made", folder.Name);
        Assert.Equal(ItemKind.Folder, folder.Kind);
        Assert.Equal(folder.Id, (await work.Provider.TryGetChildAsync(work.Folder.Id, "made", Cancellation))?.Id);
        await ExpectFailureAsync(StorageErrorKind.AlreadyExists, () => work.Provider.CreateFolderAsync(work.Folder.Id, "made", Cancellation));
        await UploadBytesAsync(work.Provider, work.Folder.Id, "taken-by-file", [1]);
        await ExpectFailureAsync(StorageErrorKind.AlreadyExists, () => work.Provider.CreateFolderAsync(work.Folder.Id, "taken-by-file", Cancellation));
    }

    /// <summary>A rename in place keeps the content; the old name is gone.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Renaming_in_place_keeps_the_content()
    {
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(3000, 61);
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "before.bin", content);
        StorageItem renamed = await work.Provider.MoveAsync(file.Id, work.Folder.Id, "after.bin", null, Cancellation);
        Assert.Equal("after.bin", renamed.Name);
        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "before.bin", Cancellation));
        Assert.Equal(content, await ReadBytesAsync(work.Provider, renamed.Id));
        if (Description.Capabilities.HasFlag(ProviderCapabilities.StableIds))
        {
            Assert.Equal(file.Id, renamed.Id);
        }

        StorageItem same = await work.Provider.MoveAsync(renamed.Id, work.Folder.Id, "after.bin", null, Cancellation);
        Assert.Equal(renamed.Id, same.Id);
    }

    /// <summary>A file and a folder with content move to another folder; the source place is empty afterwards.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Moving_a_file_and_a_folder_to_another_folder()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem source = await work.Provider.CreateFolderAsync(work.Folder.Id, "source", Cancellation);
        StorageItem target = await work.Provider.CreateFolderAsync(work.Folder.Id, "target", Cancellation);
        byte[] content = ConformanceContent.Create(1000, 71);
        StorageItem file = await UploadBytesAsync(work.Provider, source.Id, "moved.bin", content);
        StorageItem sub = await work.Provider.CreateFolderAsync(source.Id, "sub", Cancellation);
        await UploadBytesAsync(work.Provider, sub.Id, "inner.txt", [4, 2]);

        StorageItem movedFile = await work.Provider.MoveAsync(file.Id, target.Id, "moved.bin", null, Cancellation);
        Assert.Equal(content, await ReadBytesAsync(work.Provider, movedFile.Id));
        StorageItem movedFolder = await work.Provider.MoveAsync(sub.Id, target.Id, "sub-moved", null, Cancellation);
        Assert.Equal(ItemKind.Folder, movedFolder.Kind);

        Assert.Empty(await ListAllAsync(work.Provider, source.Id));
        Assert.Equal(["moved.bin", "sub-moved"], (await ListAllAsync(work.Provider, target.Id)).Select(item => item.Name).Order(StringComparer.Ordinal));
        StorageItem? inner = await work.Provider.TryGetChildAsync(movedFolder.Id, "inner.txt", Cancellation);
        Assert.NotNull(inner);
        Assert.Equal([4, 2], await ReadBytesAsync(work.Provider, inner.Id));
    }

    /// <summary>A move onto a taken name fails by default and replaces with the replace rule.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Moving_onto_a_taken_name_fails_or_replaces()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem a = await UploadBytesAsync(work.Provider, work.Folder.Id, "a.txt", [1]);
        await UploadBytesAsync(work.Provider, work.Folder.Id, "b.txt", [2]);
        await ExpectFailureAsync(StorageErrorKind.AlreadyExists, () => work.Provider.MoveAsync(a.Id, work.Folder.Id, "b.txt", null, Cancellation));

        StorageItem moved = await work.Provider.MoveAsync(a.Id, work.Folder.Id, "b.txt", new MoveOptions { Conflict = ConflictPolicy.Replace }, Cancellation);
        Assert.Equal([1], await ReadBytesAsync(work.Provider, moved.Id));
        Assert.Single(await ListAllAsync(work.Provider, work.Folder.Id));
    }

    /// <summary>A folder cannot be moved into itself or below itself.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Moving_a_folder_into_itself_is_a_conflict()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem outer = await work.Provider.CreateFolderAsync(work.Folder.Id, "outer", Cancellation);
        StorageItem inner = await work.Provider.CreateFolderAsync(outer.Id, "inner", Cancellation);
        await ExpectFailureAsync(StorageErrorKind.Conflict, () => work.Provider.MoveAsync(outer.Id, inner.Id, "outer", null, Cancellation));
        await ExpectFailureAsync(StorageErrorKind.Conflict, () => work.Provider.MoveAsync(outer.Id, outer.Id, "self", null, Cancellation));
    }

    /// <summary>A file is copied on the server; the copy is independent of the source.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Copying_a_file_on_the_server()
    {
        RequireCapability(ProviderCapabilities.ServerSideCopy);
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(4000, 81);
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "original.bin", content);
        StorageItem copy = await work.Provider.CopyAsync(file.Id, work.Folder.Id, "copy.bin", null, Cancellation);
        Assert.Equal("copy.bin", copy.Name);
        Assert.NotEqual(file.Id, copy.Id);
        Assert.Equal(content, await ReadBytesAsync(work.Provider, copy.Id));
        Assert.Equal(content, await ReadBytesAsync(work.Provider, file.Id));
        await ExpectFailureAsync(StorageErrorKind.AlreadyExists, () => work.Provider.CopyAsync(file.Id, work.Folder.Id, "copy.bin", null, Cancellation));
    }

    /// <summary>A folder with everything below it is copied on the server.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Copying_a_folder_on_the_server()
    {
        RequireCapability(ProviderCapabilities.ServerSideCopy | ProviderCapabilities.ServerSideFolderCopy);
        ConformanceWorkspace work = await StartAsync();
        StorageItem folder = await work.Provider.CreateFolderAsync(work.Folder.Id, "tree", Cancellation);
        StorageItem sub = await work.Provider.CreateFolderAsync(folder.Id, "sub", Cancellation);
        await UploadBytesAsync(work.Provider, sub.Id, "leaf.txt", [8, 8]);

        StorageItem copy = await work.Provider.CopyAsync(folder.Id, work.Folder.Id, "tree-copy", null, Cancellation);
        Assert.Equal(ItemKind.Folder, copy.Kind);
        StorageItem? copiedSub = await work.Provider.TryGetChildAsync(copy.Id, "sub", Cancellation);
        Assert.NotNull(copiedSub);
        StorageItem? leaf = await work.Provider.TryGetChildAsync(copiedSub.Id, "leaf.txt", Cancellation);
        Assert.NotNull(leaf);
        Assert.Equal([8, 8], await ReadBytesAsync(work.Provider, leaf.Id));
    }

    /// <summary>A deleted file is gone; deleting it again succeeds silently.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Deleting_a_file_and_deleting_it_again()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "delete.txt", [1, 2]);
        await work.Provider.DeleteAsync(file.Id, null, Cancellation);
        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "delete.txt", Cancellation));
        Assert.Empty(await ListAllAsync(work.Provider, work.Folder.Id));
        await work.Provider.DeleteAsync(file.Id, null, Cancellation);
    }

    /// <summary>A non-empty folder refuses a plain delete and goes with everything below on a recursive one.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Deleting_a_non_empty_folder_needs_recursion()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem folder = await work.Provider.CreateFolderAsync(work.Folder.Id, "full", Cancellation);
        StorageItem sub = await work.Provider.CreateFolderAsync(folder.Id, "sub", Cancellation);
        await UploadBytesAsync(work.Provider, sub.Id, "deep.txt", [3]);
        await UploadBytesAsync(work.Provider, folder.Id, "top.txt", [4]);

        await ExpectFailureAsync(StorageErrorKind.NotEmpty, () => work.Provider.DeleteAsync(folder.Id, null, Cancellation));
        Assert.NotNull(await work.Provider.TryGetItemAsync(folder.Id, Cancellation));

        await work.Provider.DeleteAsync(folder.Id, new DeleteOptions { Recursive = true }, Cancellation);
        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "full", Cancellation));
        Assert.Empty(await ListAllAsync(work.Provider, work.Folder.Id));
    }

    /// <summary>An empty folder is deleted without recursion.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Deleting_an_empty_folder()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem folder = await work.Provider.CreateFolderAsync(work.Folder.Id, "empty", Cancellation);
        await work.Provider.DeleteAsync(folder.Id, null, Cancellation);
        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "empty", Cancellation));
    }

    /// <summary>The root of the drive cannot be deleted.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Deleting_the_root_is_refused()
    {
        ConformanceWorkspace work = await StartAsync();
        await ExpectFailureAsync(StorageErrorKind.AccessDenied, () => work.Provider.DeleteAsync(work.Root.Id, null, Cancellation));
        Assert.NotNull(await work.Provider.TryGetItemAsync(work.Folder.Id, Cancellation));
    }

    /// <summary>Without stable handles a moved item is found under its new place; with them its handle survives.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Handles_after_a_move_follow_the_stable_id_rule()
    {
        ConformanceWorkspace work = await StartAsync();
        StorageItem folder = await work.Provider.CreateFolderAsync(work.Folder.Id, "will-move", Cancellation);
        StorageItem child = await UploadBytesAsync(work.Provider, folder.Id, "child.txt", [6]);
        StorageItem moved = await work.Provider.MoveAsync(folder.Id, work.Folder.Id, "moved", null, Cancellation);
        StorageItem? childNow = await work.Provider.TryGetChildAsync(moved.Id, "child.txt", Cancellation);
        Assert.NotNull(childNow);
        if (Description.Capabilities.HasFlag(ProviderCapabilities.StableIds))
        {
            Assert.Equal(folder.Id, moved.Id);
            Assert.Equal(child.Id, childNow.Id);
            Assert.Equal("moved", (await work.Provider.TryGetItemAsync(folder.Id, Cancellation))?.Name);
        }
        else
        {
            Assert.Null(await work.Provider.TryGetItemAsync(folder.Id, Cancellation));
        }
    }

    // ------------------------------------------------------------------ space, account, times

    /// <summary>Capacity is reported with at least one known value.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Space_information_is_reported()
    {
        RequireCapability(ProviderCapabilities.SpaceInfo);
        IStorageProvider provider = await ConnectProviderAsync();
        SpaceInfo? space = await provider.GetSpaceAsync(Cancellation);
        Assert.NotNull(space);
        Assert.False(space.IsUnknown);
        Assert.True(space.TotalBytes is null or >= 0 && space.UsedBytes is null or >= 0 && space.FreeBytes is null or >= 0);
        if (space is { TotalBytes: { } total, UsedBytes: { } used })
        {
            Assert.True(used <= total || space.FreeBytes is 0, "More is used than the capacity, but free space is not zero.");
        }
    }

    /// <summary>The signed-in account is reported with a display name.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Account_information_is_reported()
    {
        RequireCapability(ProviderCapabilities.AccountInfo);
        IStorageProvider provider = await ConnectProviderAsync();
        AccountInfo? account = await provider.GetAccountAsync(Cancellation);
        Assert.NotNull(account);
        Assert.False(string.IsNullOrWhiteSpace(account.DisplayName));
    }

    /// <summary>A modification time given with an upload is stored at the store's resolution.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Modified_time_round_trips_through_an_upload()
    {
        RequireCapability(ProviderCapabilities.ModifiedTimeOnUpload);
        ConformanceWorkspace work = await StartAsync();
        var time = new DateTimeOffset(2021, 3, 4, 5, 6, 7, 890, TimeSpan.Zero);
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "dated.txt", [1], new UploadOptions { ModifiedUtc = time });
        TimeSpan resolution = work.Provider.Info.Limits.TimestampResolution;
        AssertSameTime(time, file.ModifiedUtc, resolution);
        AssertSameTime(time, (await work.Provider.TryGetItemAsync(file.Id, Cancellation))?.ModifiedUtc, resolution);
    }

    /// <summary>The modification time of an existing item can be set and is reported at the store's resolution.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Modified_time_round_trips_through_set_times()
    {
        RequireCapability(ProviderCapabilities.SetModifiedTime);
        ConformanceWorkspace work = await StartAsync();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "touched.txt", [1, 2, 3]);
        var time = new DateTimeOffset(2019, 12, 31, 23, 59, 58, 500, TimeSpan.Zero);
        StorageItem updated = await work.Provider.SetTimesAsync(file.Id, time, null, Cancellation);
        TimeSpan resolution = work.Provider.Info.Limits.TimestampResolution;
        AssertSameTime(time, updated.ModifiedUtc, resolution);
        StorageItem? again = await work.Provider.TryGetItemAsync(updated.Id, Cancellation);
        Assert.NotNull(again);
        AssertSameTime(time, again.ModifiedUtc, resolution);
        Assert.Equal([1, 2, 3], await ReadBytesAsync(work.Provider, again.Id));
    }

    /// <summary>The creation time of an existing item can be set.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Created_time_can_be_set()
    {
        RequireCapability(ProviderCapabilities.SetCreatedTime);
        ConformanceWorkspace work = await StartAsync();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "born.txt", [1]);
        var time = new DateTimeOffset(2010, 1, 2, 3, 4, 5, TimeSpan.Zero);
        StorageItem updated = await work.Provider.SetTimesAsync(file.Id, null, time, Cancellation);
        AssertSameTime(time, updated.CreatedUtc, work.Provider.Info.Limits.TimestampResolution);
    }

    /// <summary>Every optional member whose capability flag is absent fails as not supported (or returns its documented nothing value).</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Optional_members_without_their_flag_are_refused_as_not_supported()
    {
        ProviderCapabilities caps = Description.Capabilities;
        TestSkip.When(
            caps.HasFlag(ProviderCapabilities.UploadSessions) && caps.HasFlag(ProviderCapabilities.ServerSideCopy | ProviderCapabilities.ServerSideFolderCopy)
            && (caps.HasFlag(ProviderCapabilities.SetModifiedTime) || caps.HasFlag(ProviderCapabilities.SetCreatedTime))
            && caps.HasFlag(ProviderCapabilities.Trash) && caps.HasFlag(ProviderCapabilities.PersistentUploadSession)
            && caps.HasFlag(ProviderCapabilities.SpaceInfo) && caps.HasFlag(ProviderCapabilities.AccountInfo),
            "The backend has every optional member.");
        ConformanceWorkspace work = await StartAsync();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "optional.txt", [1]);
        if (!caps.HasFlag(ProviderCapabilities.UploadSessions))
        {
            await ExpectFailureAsync(
                StorageErrorKind.NotSupported,
                () => work.Provider.BeginUploadAsync(UploadTarget.NewChild(work.Folder.Id, "session.bin"), 10, null, Cancellation));
        }

        if (!caps.HasFlag(ProviderCapabilities.PersistentUploadSession))
        {
            Assert.Null(await work.Provider.ResumeUploadAsync("no-such-session", Cancellation));
        }

        if (!caps.HasFlag(ProviderCapabilities.ServerSideCopy))
        {
            await ExpectFailureAsync(StorageErrorKind.NotSupported, () => work.Provider.CopyAsync(file.Id, work.Folder.Id, "copy.txt", null, Cancellation));
        }
        else if (!caps.HasFlag(ProviderCapabilities.ServerSideFolderCopy))
        {
            StorageItem folder = await work.Provider.CreateFolderAsync(work.Folder.Id, "no-folder-copy", Cancellation);
            await ExpectFailureAsync(StorageErrorKind.NotSupported, () => work.Provider.CopyAsync(folder.Id, work.Folder.Id, "folder-copy", null, Cancellation));
        }

        if (!caps.HasFlag(ProviderCapabilities.SetModifiedTime) && !caps.HasFlag(ProviderCapabilities.SetCreatedTime))
        {
            await ExpectFailureAsync(
                StorageErrorKind.NotSupported,
                () => work.Provider.SetTimesAsync(file.Id, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, Cancellation));
        }

        if (!caps.HasFlag(ProviderCapabilities.Trash))
        {
            await ExpectFailureAsync(
                StorageErrorKind.NotSupported,
                () => work.Provider.DeleteAsync(file.Id, new DeleteOptions { Mode = DeleteMode.Trash }, Cancellation));
            Assert.NotNull(await work.Provider.TryGetItemAsync(file.Id, Cancellation));
        }

        if (!caps.HasFlag(ProviderCapabilities.SpaceInfo))
        {
            Assert.Null(await work.Provider.GetSpaceAsync(Cancellation));
        }

        if (!caps.HasFlag(ProviderCapabilities.AccountInfo))
        {
            Assert.Null(await work.Provider.GetAccountAsync(Cancellation));
        }
    }

    /// <summary>Items report digests in the algorithms the store names; standard digests match the content.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Content_digests_match_the_content()
    {
        RequireCapability(ProviderCapabilities.ContentHash);
        ConformanceWorkspace work = await StartAsync();
        byte[] content = ConformanceContent.Create(12_345, 91);
        StorageItem uploaded = await UploadBytesAsync(work.Provider, work.Folder.Id, "digest.bin", content);
        StorageItem? file = await work.Provider.TryGetItemAsync(uploaded.Id, Cancellation);
        Assert.NotNull(file);
        Assert.NotEmpty(file.Hashes);
        foreach (ContentHash hash in file.Hashes)
        {
            Assert.Contains(hash.Algorithm, work.Provider.Info.ContentHashAlgorithms);
            string? expected = hash.Algorithm switch
            {
                HashAlgorithms.Md5 => Convert.ToHexStringLower(MD5.HashData(content)),
                HashAlgorithms.Sha1 => Convert.ToHexStringLower(SHA1.HashData(content)),
                HashAlgorithms.Sha256 => Convert.ToHexStringLower(SHA256.HashData(content)),
                _ => null,
            };
            if (expected is not null)
            {
                Assert.True(hash.Matches(new ContentHash(hash.Algorithm, expected)), $"The {hash.Algorithm} digest does not match the content.");
            }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
