using Drivio.Core.Storage;
using Xunit;

namespace Drivio.Testing.Conformance;

public abstract partial class ProviderConformanceSuite
{
    // ------------------------------------------------------------------ in-place writes

    /// <summary>A range written in place, an append and a length change leave exactly the expected bytes.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task In_place_writes_change_only_what_they_name()
    {
        TestSkip.Unless(
            Description.Capabilities.HasFlag(ProviderCapabilities.RandomWrite) || Description.Capabilities.HasFlag(ProviderCapabilities.Append),
            "The backend writes whole files only.");
        ConformanceWorkspace work = await StartAsync();
        IRandomWriteOperations? writes = work.Provider.GetFeature<IRandomWriteOperations>();
        TestSkip.Unless(writes is not null, "The provider reports in-place writes but does not offer IRandomWriteOperations yet.");
        byte[] expected = [1, 2, 3, 4, 5, 6, 7, 8];
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "in-place.bin", expected);

        if (Description.Capabilities.HasFlag(ProviderCapabilities.RandomWrite))
        {
            using (var middle = new MemoryStream([9, 9]))
            {
                file = await writes!.WriteAtAsync(file.Id, 3, middle, 2, null, Cancellation);
            }

            expected = [1, 2, 3, 9, 9, 6, 7, 8];
            Assert.Equal(expected.Length, file.Size);
            Assert.Equal(expected, await ReadBytesAsync(work.Provider, file.Id, 0, null));

            file = await writes!.SetLengthAsync(file.Id, 5, Cancellation);
            expected = [1, 2, 3, 9, 9];
            Assert.Equal(5, file.Size);
            Assert.Equal(expected, await ReadBytesAsync(work.Provider, file.Id, 0, null));
        }

        if (Description.Capabilities.HasFlag(ProviderCapabilities.Append))
        {
            using var tail = new MemoryStream([4, 2]);
            file = await writes!.AppendAsync(file.Id, tail, 2, null, Cancellation);
            expected = [.. expected, 4, 2];
            Assert.Equal(expected.Length, file.Size);
            Assert.Equal(expected, await ReadBytesAsync(work.Provider, file.Id, 0, null));
        }
    }

    // ------------------------------------------------------------------ upload sessions

    /// <summary>A file sent in several parts of a session reads back unchanged; the committed count follows the parts.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task An_upload_session_assembles_its_parts()
    {
        RequireCapability(ProviderCapabilities.UploadSessions);
        ConformanceWorkspace work = await StartAsync();
        ProviderLimits limits = work.Provider.Info.Limits;
        long length = LengthForParts(limits, 3);
        IUploadSession session = await work.Provider.BeginUploadAsync(UploadTarget.NewChild(work.Folder.Id, "parts.bin"), length, null, Cancellation);
        await using (session)
        {
            IReadOnlyList<UploadPart> parts = UploadPlan.Create(length, limits.PreferredPartSize ?? limits.MinPartSize, limits, session.PartSize);
            Assert.True(parts.Count >= 2, "The plan should have several parts.");
            Assert.Equal(0, session.CommittedBytes);
            foreach (UploadPart part in parts)
            {
                using Stream content = ConformanceContent.OpenRead(part.Length, 101, part.Offset);
                await session.WritePartAsync(part.Offset, content, part.Length, part.IsLast, null, Cancellation);
                Assert.Equal(part.Offset + part.Length, session.CommittedBytes);
            }

            Assert.Equal(length, await session.QueryCommittedAsync(Cancellation));
            StorageItem file = await session.CompleteAsync(Cancellation);
            Assert.Equal("parts.bin", file.Name);
            Assert.Equal(length, file.Size);
            (long readLength, byte[] hash) = await ReadHashAsync(work.Provider, file.Id);
            Assert.Equal(length, readLength);
            Assert.Equal(ConformanceContent.Hash(length, 101), hash);
        }
    }

    /// <summary>An aborted session leaves nothing behind.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task An_aborted_upload_session_leaves_nothing()
    {
        RequireCapability(ProviderCapabilities.UploadSessions);
        ConformanceWorkspace work = await StartAsync();
        ProviderLimits limits = work.Provider.Info.Limits;
        long length = LengthForParts(limits, 2);
        IUploadSession session = await work.Provider.BeginUploadAsync(UploadTarget.NewChild(work.Folder.Id, "aborted.bin"), length, null, Cancellation);
        await using (session)
        {
            IReadOnlyList<UploadPart> parts = UploadPlan.Create(length, limits.PreferredPartSize ?? limits.MinPartSize, limits, session.PartSize);
            using (Stream content = ConformanceContent.OpenRead(parts[0].Length, 102))
            {
                await session.WritePartAsync(0, content, parts[0].Length, parts[0].IsLast, null, Cancellation);
            }

            await session.AbortAsync(Cancellation);
            await session.AbortAsync(Cancellation);
        }

        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "aborted.bin", Cancellation));
    }

    /// <summary>A session is re-attached through its resume token by another provider instance and finished there.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task An_upload_session_resumes_from_its_token_in_another_instance()
    {
        RequireCapability(ProviderCapabilities.UploadSessions | ProviderCapabilities.PersistentUploadSession);
        ConformanceWorkspace work = await StartAsync();
        ProviderLimits limits = work.Provider.Info.Limits;
        long length = LengthForParts(limits, 3);
        string token;
        IReadOnlyList<UploadPart> parts;
        IUploadSession first = await work.Provider.BeginUploadAsync(UploadTarget.NewChild(work.Folder.Id, "resumed.bin"), length, null, Cancellation);
        await using (first)
        {
            Assert.NotNull(first.ResumeToken);
            token = first.ResumeToken;
            parts = UploadPlan.Create(length, limits.PreferredPartSize ?? limits.MinPartSize, limits, first.PartSize);
            using Stream content = ConformanceContent.OpenRead(parts[0].Length, 103);
            await first.WritePartAsync(0, content, parts[0].Length, parts[0].IsLast, null, Cancellation);
        }

        IStorageProvider second = await ConnectProviderAsync();
        IUploadSession? resumed = await second.ResumeUploadAsync(token, Cancellation);
        Assert.NotNull(resumed);
        await using (resumed)
        {
            Assert.Equal(parts[0].Length, resumed.CommittedBytes);
            foreach (UploadPart part in parts.Skip(1))
            {
                using Stream content = ConformanceContent.OpenRead(part.Length, 103, part.Offset);
                await resumed.WritePartAsync(part.Offset, content, part.Length, part.IsLast, null, Cancellation);
            }

            StorageItem file = await resumed.CompleteAsync(Cancellation);
            Assert.Equal(length, file.Size);
        }

        (long readLength, byte[] hash) = await ReadHashAsync(work.Provider, (await work.Provider.TryGetChildAsync(work.Folder.Id, "resumed.bin", Cancellation))!.Id);
        Assert.Equal(length, readLength);
        Assert.Equal(ConformanceContent.Hash(length, 103), hash);
        Assert.Null(await second.ResumeUploadAsync(token, Cancellation));
    }

    /// <summary>Parts of a parallel session may arrive concurrently and out of order.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Parallel_parts_may_arrive_out_of_order()
    {
        RequireCapability(ProviderCapabilities.UploadSessions | ProviderCapabilities.ParallelParts);
        ConformanceWorkspace work = await StartAsync();
        ProviderLimits limits = work.Provider.Info.Limits;
        long length = LengthForParts(limits, 4);
        IUploadSession session = await work.Provider.BeginUploadAsync(UploadTarget.NewChild(work.Folder.Id, "parallel.bin"), length, null, Cancellation);
        await using (session)
        {
            IReadOnlyList<UploadPart> parts = UploadPlan.Create(length, limits.PreferredPartSize ?? limits.MinPartSize, limits, session.PartSize);
            await Parallel.ForEachAsync(
                parts.Reverse(),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, limits.MaxParallelParts), CancellationToken = Cancellation },
                async (part, token) =>
                {
                    using Stream content = ConformanceContent.OpenRead(part.Length, 104, part.Offset);
                    await session.WritePartAsync(part.Offset, content, part.Length, part.IsLast, null, token);
                });
            Assert.Equal(length, await session.QueryCommittedAsync(Cancellation));
            StorageItem file = await session.CompleteAsync(Cancellation);
            (long readLength, byte[] hash) = await ReadHashAsync(work.Provider, file.Id);
            Assert.Equal(length, readLength);
            Assert.Equal(ConformanceContent.Hash(length, 104), hash);
        }
    }

    /// <summary>Upload, move and delete with a stale version precondition fail as a conflict and change nothing.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Stale_version_preconditions_are_conflicts()
    {
        RequireCapability(ProviderCapabilities.ConditionalWrite);
        ConformanceWorkspace work = await StartAsync();
        StorageItem first = await UploadBytesAsync(work.Provider, work.Folder.Id, "guarded.txt", [1]);
        Assert.NotNull(first.Version);
        StorageItem second = await UploadBytesAsync(work.Provider, work.Folder.Id, "guarded.txt", [2]);
        Assert.NotEqual(first.Version, second.Version);
        string? stale = first.Version;

        using (var content = new MemoryStream([3]))
        {
            await ExpectFailureAsync(
                StorageErrorKind.Conflict,
                () => work.Provider.UploadAsync(UploadTarget.Replace(second.Id), content, 1, new UploadOptions { IfVersion = stale }, null, Cancellation));
        }

        await ExpectFailureAsync(
            StorageErrorKind.Conflict,
            () => work.Provider.MoveAsync(second.Id, work.Folder.Id, "moved.txt", new MoveOptions { IfVersion = stale }, Cancellation));
        await ExpectFailureAsync(
            StorageErrorKind.Conflict,
            () => work.Provider.DeleteAsync(second.Id, new DeleteOptions { IfVersion = stale }, Cancellation));
        await ExpectFailureAsync(
            StorageErrorKind.Conflict,
            () => ReadBytesAsync(work.Provider, second.Id, 0, null, new ReadOptions { IfVersion = stale }));
        Assert.Equal([2], await ReadBytesAsync(work.Provider, second.Id, 0, null, new ReadOptions { IfVersion = second.Version }));
    }

    // ------------------------------------------------------------------ change detection

    /// <summary>A change made after a cursor is reported from that cursor.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task The_change_feed_reports_a_new_file()
    {
        RequireCapability(ProviderCapabilities.ChangeFeed);
        ConformanceWorkspace work = await StartAsync();
        IChangeFeed feed = work.Provider.Changes!;
        string cursor = await feed.GetCurrentCursorAsync(Cancellation);
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "changed.txt", [1]);

        var seen = new List<Change>();
        for (int round = 0; round < 50; round++)
        {
            ChangeBatch batch = await feed.GetChangesAsync(cursor, Cancellation);
            Assert.False(batch.ResetRequired);
            Assert.NotNull(batch.NextCursor);
            seen.AddRange(batch.Changes);
            cursor = batch.NextCursor;
            if (seen.Exists(change => change.Id == file.Id) && !batch.HasMore)
            {
                break;
            }

            if (!batch.HasMore)
            {
                await feed.WaitForChangesAsync(cursor, TimeSpan.FromSeconds(2), Cancellation);
            }
        }

        Change last = seen.Last(change => change.Id == file.Id);
        Assert.Equal(ChangeKind.Upserted, last.Kind);
        ChangeBatch quiet = await feed.GetChangesAsync(cursor, Cancellation);
        Assert.DoesNotContain(quiet.Changes, change => change.Id == file.Id);
    }

    /// <summary>With long poll, a wait returns as soon as something changed.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task A_long_poll_returns_when_something_changed()
    {
        RequireCapability(ProviderCapabilities.ChangeFeed | ProviderCapabilities.ChangeLongPoll);
        ConformanceWorkspace work = await StartAsync();
        IChangeFeed feed = work.Provider.Changes!;
        string cursor = await feed.GetCurrentCursorAsync(Cancellation);
        Task<bool> wait = feed.WaitForChangesAsync(cursor, TimeSpan.FromMinutes(2), Cancellation);
        await UploadBytesAsync(work.Provider, work.Folder.Id, "poke.txt", [1]);
        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(60), Cancellation));
    }

    /// <summary>A folder's version changes when a child is added.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task A_folder_version_changes_with_its_children()
    {
        RequireCapability(ProviderCapabilities.FolderVersion);
        ConformanceWorkspace work = await StartAsync();
        string? before = (await work.Provider.TryGetItemAsync(work.Folder.Id, Cancellation))?.Version;
        Assert.NotNull(before);
        await UploadBytesAsync(work.Provider, work.Folder.Id, "child.txt", [1]);
        string? after = (await work.Provider.TryGetItemAsync(work.Folder.Id, Cancellation))?.Version;
        Assert.NotEqual(before, after);
    }

    // ------------------------------------------------------------------ trash and versions

    /// <summary>A deleted item is listed in the trash, can be restored to its place, and can be removed from the trash for good.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task The_trash_lists_restores_and_purges()
    {
        RequireCapability(ProviderCapabilities.Trash);
        ConformanceWorkspace work = await StartAsync();
        ITrashOperations trash = work.Provider.RequireFeature<ITrashOperations>();
        TrashActions actions = trash.SupportedActions;
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "trashed.txt", [7, 7, 7]);
        await work.Provider.DeleteAsync(file.Id, new DeleteOptions { Mode = DeleteMode.Trash }, Cancellation);
        Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "trashed.txt", Cancellation));
        TestSkip.Unless(actions.HasFlag(TrashActions.List), "The trash cannot be listed on this backend.");

        TrashEntry entry = await FindInTrashAsync(trash, work.Folder.Id, "trashed.txt");
        Assert.True(entry.Item.Has(ItemFlags.Trashed));

        if (actions.HasFlag(TrashActions.Restore))
        {
            StorageItem restored = await trash.RestoreAsync(entry.Item.Id, null, Cancellation);
            Assert.Equal("trashed.txt", restored.Name);
            Assert.Equal([7, 7, 7], await ReadBytesAsync(work.Provider, restored.Id));
            await work.Provider.DeleteAsync(restored.Id, new DeleteOptions { Mode = DeleteMode.Trash }, Cancellation);
            entry = await FindInTrashAsync(trash, work.Folder.Id, "trashed.txt");
        }

        if (actions.HasFlag(TrashActions.DeleteItem))
        {
            await trash.DeleteFromTrashAsync(entry.Item.Id, Cancellation);
            await trash.DeleteFromTrashAsync(entry.Item.Id, Cancellation);
            await foreach (TrashPage page in trash.ListTrashAsync(new TrashListOptions { OriginalFolder = work.Folder.Id }, Cancellation))
            {
                Assert.DoesNotContain(page.Entries, candidate => candidate.Item.Id == entry.Item.Id);
            }
        }

        if (actions.HasFlag(TrashActions.Empty) && Description.MayEmptyTrash)
        {
            StorageItem other = await UploadBytesAsync(work.Provider, work.Folder.Id, "emptied.txt", [1]);
            await work.Provider.DeleteAsync(other.Id, new DeleteOptions { Mode = DeleteMode.Trash }, Cancellation);
            await trash.EmptyTrashAsync(Cancellation);
            await foreach (TrashPage page in trash.ListTrashAsync(null, Cancellation))
            {
                Assert.Empty(page.Entries);
            }
        }
    }

    /// <summary>Replacing content keeps the earlier version, which can be listed, read and made current again.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Earlier_versions_are_listed_read_and_restored()
    {
        RequireCapability(ProviderCapabilities.Revisions);
        ConformanceWorkspace work = await StartAsync();
        IRevisionOperations revisions = work.Provider.RequireFeature<IRevisionOperations>();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "history.txt", [1, 1]);
        file = await UploadBytesAsync(work.Provider, work.Folder.Id, "history.txt", [2, 2, 2]);

        var all = new List<Revision>();
        await foreach (RevisionPage page in revisions.ListRevisionsAsync(file.Id, null, Cancellation))
        {
            all.AddRange(page.Revisions);
        }

        Assert.True(all.Count >= 2, "Two uploads should give at least two versions.");
        Revision earlier = all.First(revision => !revision.IsCurrent && !revision.IsDeleted);
        Assert.Equal(2, earlier.Size);
        RevisionActions supported = revisions.Support.Actions;
        if (supported.HasFlag(RevisionActions.Download) && earlier.Actions.HasFlag(RevisionActions.Download))
        {
            Stream old = await revisions.OpenRevisionReadAsync(file.Id, earlier.Id, 0, null, Cancellation);
            await using (old)
            {
                using var buffer = new MemoryStream();
                await old.CopyToAsync(buffer, Cancellation);
                Assert.Equal([1, 1], buffer.ToArray());
            }
        }

        if (supported.HasFlag(RevisionActions.Restore) && earlier.Actions.HasFlag(RevisionActions.Restore))
        {
            StorageItem restored = await revisions.RestoreRevisionAsync(file.Id, earlier.Id, Cancellation);
            Assert.Equal([1, 1], await ReadBytesAsync(work.Provider, restored.Id));
        }
    }

    // ------------------------------------------------------------------ links, locks, check-out

    /// <summary>A share link is created, found among the item's links, reused, and revoked.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Share_links_are_created_listed_and_revoked()
    {
        RequireCapability(ProviderCapabilities.ShareLinks);
        ConformanceWorkspace work = await StartAsync();
        IShareLinkOperations links = work.Provider.RequireFeature<IShareLinkOperations>();
        TestSkip.Unless(links.Support.CreateLinks, "Share links cannot be created on this backend.");
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "shared.txt", [1]);
        ShareLink link = await links.CreateShareLinkAsync(file.Id, null, Cancellation);
        Assert.True(link.Url.IsAbsoluteUri);
        ShareLink again = await links.CreateShareLinkAsync(file.Id, new ShareLinkRequest { Audience = link.Audience, Role = link.Role }, Cancellation);
        Assert.Equal(link.Url, again.Url);

        if (links.Support.ReadLinks)
        {
            ItemLinks itemLinks = await links.GetLinksAsync(file.Id, Cancellation);
            Assert.Contains(itemLinks.ShareLinks, candidate => candidate.Url == link.Url);
        }

        if (links.Support.RevokeLinks)
        {
            await links.RevokeShareLinkAsync(file.Id, link.Id, Cancellation);
            await links.RevokeShareLinkAsync(file.Id, link.Id, Cancellation);
            if (links.Support.ReadLinks)
            {
                Assert.DoesNotContain((await links.GetLinksAsync(file.Id, Cancellation)).ShareLinks, candidate => candidate.Url == link.Url);
            }
        }
    }

    /// <summary>Items have an address in the service's web interface.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Items_have_a_web_address()
    {
        RequireCapability(ProviderCapabilities.WebLinks);
        ConformanceWorkspace work = await StartAsync();
        IShareLinkOperations links = work.Provider.RequireFeature<IShareLinkOperations>();
        Assert.True(links.Support.WebLinks);
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "web.txt", [1]);
        ItemLinks itemLinks = await links.GetLinksAsync(file.Id, Cancellation);
        Assert.NotNull(itemLinks.WebUrl);
        Assert.True(itemLinks.WebUrl.IsAbsoluteUri);
    }

    /// <summary>A lock is taken, shown, refreshed and released; while held another client cannot change the file.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task A_lock_keeps_other_clients_out_until_released()
    {
        RequireCapability(ProviderCapabilities.Locking);
        ConformanceWorkspace work = await StartAsync();
        IFileLockOperations locks = work.Provider.RequireFeature<IFileLockOperations>();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "locked.txt", [1]);
        FileLock taken = await locks.LockAsync(file.Id, new LockRequest { Owner = "conformance" }, Cancellation);
        Assert.True(taken.IsOwnedByCaller);
        Assert.False(string.IsNullOrEmpty(taken.Token));
        try
        {
            if (locks.Support.ReadState)
            {
                LockState state = await locks.GetLockStateAsync(file.Id, Cancellation);
                Assert.True(state.IsLocked);
                Assert.False(state.IsLockedByOther);
            }

            IStorageProvider other = await ConnectProviderAsync();
            await ExpectFailureAsync(StorageErrorKind.Locked, () => other.DeleteAsync(file.Id, null, Cancellation));
            using (var content = new MemoryStream([9]))
            {
                await ExpectFailureAsync(StorageErrorKind.Locked, () => other.UploadAsync(UploadTarget.Replace(file.Id), content, 1, null, null, Cancellation));
            }

            // The holder itself may change the file.
            StorageItem changed = await UploadBytesAsync(work.Provider, work.Folder.Id, "locked.txt", [2]);
            Assert.Equal([2], await ReadBytesAsync(work.Provider, changed.Id));

            if (locks.Support.Timeouts)
            {
                FileLock refreshed = await locks.RefreshLockAsync(changed.Id, taken.Token, TimeSpan.FromMinutes(5), Cancellation);
                Assert.True(refreshed.IsOwnedByCaller);
            }
        }
        finally
        {
            await locks.UnlockAsync(file.Id, taken.Token, Cancellation);
        }

        await locks.UnlockAsync(file.Id, taken.Token, Cancellation);
        Assert.False((await locks.GetLockStateAsync(file.Id, Cancellation)).IsLocked);
        await ExpectFailureAsync(StorageErrorKind.Conflict, () => locks.RefreshLockAsync(file.Id, taken.Token, null, Cancellation));
    }

    /// <summary>A file is checked out, shown as checked out by the caller, and checked in again.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Check_out_and_check_in()
    {
        RequireCapability(ProviderCapabilities.CheckOut);
        ConformanceWorkspace work = await StartAsync();
        ICheckOutOperations checkOut = work.Provider.RequireFeature<ICheckOutOperations>();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "document.txt", [1]);
        StorageItem checkedOut = await checkOut.CheckOutAsync(file.Id, Cancellation);
        Assert.True(checkedOut.Has(ItemFlags.CheckedOut));
        CheckOutState state = await checkOut.GetCheckOutStateAsync(file.Id, Cancellation);
        Assert.True(state.IsCheckedOut);
        Assert.True(state.IsCheckedOutByCaller);
        await ExpectFailureAsync(StorageErrorKind.CheckedOut, () => checkOut.CheckOutAsync(file.Id, Cancellation));

        StorageItem checkedIn = await checkOut.CheckInAsync(file.Id, new CheckInRequest { Comment = "conformance" }, Cancellation);
        Assert.False(checkedIn.Has(ItemFlags.CheckedOut));
        Assert.False((await checkOut.GetCheckOutStateAsync(file.Id, Cancellation)).IsCheckedOut);
        await ExpectFailureAsync(StorageErrorKind.CheckedOut, () => checkOut.CheckInAsync(file.Id, null, Cancellation));
    }

    // ------------------------------------------------------------------ bulk, thumbnails, commands

    /// <summary>The multi-item operations the backend performs report one result per item and progress that ends completed.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Bulk_operations_process_every_item()
    {
        RequireCapability(ProviderCapabilities.BulkOperations);
        ConformanceWorkspace work = await StartAsync();
        IBulkOperations bulk = work.Provider.RequireFeature<IBulkOperations>();
        BulkActions actions = bulk.SupportedActions;
        Assert.NotEqual(BulkActions.None, actions);
        StorageItem a = await UploadBytesAsync(work.Provider, work.Folder.Id, "a.txt", [1]);
        StorageItem b = await UploadBytesAsync(work.Provider, work.Folder.Id, "b.txt", [2]);
        StorageItem target = await work.Provider.CreateFolderAsync(work.Folder.Id, "target", Cancellation);
        var reports = new List<BulkProgress>();
        var progress = new SynchronousProgress<BulkProgress>(report =>
        {
            lock (reports)
            {
                reports.Add(report);
            }
        });

        if (actions.HasFlag(BulkActions.Copy))
        {
            BulkResult copied = await bulk.CopyAsync([a.Id, b.Id], target.Id, null, progress, Cancellation);
            Assert.True(copied.IsCompleteSuccess);
            Assert.Equal([a.Id, b.Id], copied.Items.Select(item => item.Source));
            Assert.Equal(2, (await ListAllAsync(work.Provider, target.Id)).Count);
            Assert.NotNull(await work.Provider.TryGetItemAsync(a.Id, Cancellation));
        }

        if (actions.HasFlag(BulkActions.Move))
        {
            StorageItem moveTarget = await work.Provider.CreateFolderAsync(work.Folder.Id, "move-target", Cancellation);
            BulkResult moved = await bulk.MoveAsync([a.Id], moveTarget.Id, null, progress, Cancellation);
            Assert.True(moved.IsCompleteSuccess);
            Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "a.txt", Cancellation));
            Assert.NotNull(await work.Provider.TryGetChildAsync(moveTarget.Id, "a.txt", Cancellation));
        }

        if (actions.HasFlag(BulkActions.Delete))
        {
            BulkResult deleted = await bulk.DeleteAsync([b.Id, target.Id], null, progress, Cancellation);
            Assert.True(deleted.IsCompleteSuccess);
            Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "b.txt", Cancellation));
            Assert.Null(await work.Provider.TryGetChildAsync(work.Folder.Id, "target", Cancellation));
        }

        lock (reports)
        {
            Assert.NotEmpty(reports);
            Assert.Contains(reports, report => report.State is BulkOperationState.Completed or BulkOperationState.Failed);
        }
    }

    /// <summary>A thumbnail request answers with an image or with "none"; a missing item is not found.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Thumbnails_are_served_or_absent()
    {
        RequireCapability(ProviderCapabilities.Thumbnails);
        ConformanceWorkspace work = await StartAsync();
        IThumbnailSource thumbnails = work.Provider.RequireFeature<IThumbnailSource>();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "picture.png", ConformanceContent.Create(2048, 111));
        ThumbnailContent? image = await thumbnails.OpenThumbnailAsync(file.Id, new ThumbnailRequest(96, 96), Cancellation);
        if (image is not null)
        {
            await using (image)
            {
                Assert.StartsWith("image/", image.MimeType, StringComparison.Ordinal);
                using var buffer = new MemoryStream();
                await image.Content.CopyToAsync(buffer, Cancellation);
                Assert.True(buffer.Length > 0);
            }
        }

        await work.Provider.DeleteAsync(file.Id, null, Cancellation);
        await ExpectFailureAsync(StorageErrorKind.NotFound, () => thumbnails.OpenThumbnailAsync(file.Id, new ThumbnailRequest(96, 96), Cancellation));
    }

    /// <summary>Service commands are listed for a selection; an unknown command is not supported.</summary>
    /// <returns>A task.</returns>
    [SkippableFact]
    public async Task Service_commands_are_listed_and_unknown_ones_refused()
    {
        RequireCapability(ProviderCapabilities.CustomCommands);
        ConformanceWorkspace work = await StartAsync();
        ICustomCommands commands = work.Provider.RequireFeature<ICustomCommands>();
        StorageItem file = await UploadBytesAsync(work.Provider, work.Folder.Id, "command.txt", [1]);
        IReadOnlyList<ProviderCommand> list = await commands.GetCommandsAsync([file.Id], Cancellation);
        Assert.NotNull(list);
        Assert.All(list, command => Assert.True(command.Kind == ProviderCommandKind.Separator || !string.IsNullOrEmpty(command.Key)));
        await ExpectFailureAsync(
            StorageErrorKind.NotSupported,
            () => commands.InvokeAsync(new ProviderCommandInvocation { CommandKey = "conformance.no-such-command", Items = [file.Id] }, null, Cancellation));
    }

    private static long LengthForParts(ProviderLimits limits, int parts)
    {
        long partSize = limits.PreferredPartSize ?? limits.ClampPartSize(limits.MinPartSize);
        partSize = limits.ClampPartSize(partSize);
        return (partSize * (parts - 1)) + (partSize / 2) + 1;
    }

    private async Task<TrashEntry> FindInTrashAsync(ITrashOperations trash, ItemId folder, string name)
    {
        await foreach (TrashPage page in trash.ListTrashAsync(new TrashListOptions { OriginalFolder = folder }, Cancellation))
        {
            foreach (TrashEntry entry in page.Entries)
            {
                if (entry.Item.Name == name)
                {
                    return entry;
                }
            }
        }

        Assert.Fail($"'{name}' is not in the trash.");
        throw new InvalidOperationException("Unreachable.");
    }
}
