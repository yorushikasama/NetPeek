using NetPeek.Installer;
using Xunit;

namespace NetPeek.Installer.Tests;

public sealed class InstallerTransactionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("NetPeekTransactionTests-");

    [Fact]
    public void PreparationAndPartialSwapPreserveOldFiles()
    {
        var tx = Transaction();
        var oldApp = Write("NetPeek.exe", "old app");
        var oldDll = Write("collector/" + Defs.CollectorExeName, "old collector");
        var unknown = Write("unrelated.txt", "keep");
        var app = new InstallFile(oldApp, Write("work/new-app", "new app"), At("work/app-backup"), false);
        var collector = new InstallFile(At("collector"), At("work/missing-new-collector"), At("work/collector-backup"), true);
        app.Snapshot(tx);
        collector.Snapshot(tx);
        Assert.Equal("old app", File.ReadAllText(oldApp));
        Assert.Equal("old collector", File.ReadAllText(oldDll));

        app.Swap(tx, () => true);
        Assert.ThrowsAny<IOException>(() => collector.Swap(tx, () => true));
        Assert.Equal("new app", File.ReadAllText(oldApp));
        Assert.False(Directory.Exists(At("collector")));
        var result = tx.Rollback([]);

        Assert.Empty(result.Failed);
        Assert.Equal(3, result.Restored);
        Assert.Equal("old app", File.ReadAllText(oldApp));
        Assert.Equal("old collector", File.ReadAllText(oldDll));
        Assert.Equal("keep", File.ReadAllText(unknown));
        Assert.False(Directory.Exists(At("work")));
    }

    [Fact]
    public void UnknownCollectorContentBlocksSnapshotAndSizing()
    {
        var unknown = Write("collector/local/keep.txt", "data");
        var tx = Transaction();
        var collector = new InstallFile(At("collector"), At("work/staged"), At("work/snapshot"), true);

        Assert.Contains("请先移出", Assert.Throws<IOException>(() => collector.Snapshot(tx)).Message);
        Assert.Throws<IOException>(() => InstallFile.Measure(collector.Live, isDirectory: true));
        Assert.False(Directory.Exists(collector.Backup));
        Assert.Equal("data", File.ReadAllText(unknown));
    }

    [Fact]
    public void NewUnknownCollectorContentBlocksSwapWithoutMovingOldFiles()
    {
        var installed = Write("collector/" + Defs.CollectorExeName, "old");
        var staged = Write("work/staged/" + Defs.CollectorExeName, "new");
        var tx = Transaction();
        var collector = new InstallFile(At("collector"), Path.GetDirectoryName(staged)!, At("work/snapshot"), true);
        collector.Snapshot(tx);
        var unknown = Write("collector/late.txt", "data");

        Assert.Throws<IOException>(() => collector.Swap(tx, () => true));
        Assert.Empty(tx.Rollback([]).Failed);
        Assert.Equal("old", File.ReadAllText(installed));
        Assert.Equal("data", File.ReadAllText(unknown));
        Assert.False(Directory.Exists(At("work")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CleanupDoesNotDeleteUnknownContentInTransactionWorkspace(bool commit)
    {
        var installed = Write("collector/" + Defs.CollectorExeName, "old");
        var staged = Write("work/staged/" + Defs.CollectorExeName, "new");
        var tx = Transaction();
        var collector = new InstallFile(At("collector"), Path.GetDirectoryName(staged)!, At("work/snapshot"), true);
        collector.Snapshot(tx);
        collector.Swap(tx, () => true);
        var unknown = Write("work/snapshot.original/local.txt", "data");

        if (commit)
        {
            Assert.Contains("已保留", tx.Commit());
            Assert.Equal("new", File.ReadAllText(installed));
            Assert.Equal("data", File.ReadAllText(unknown));
            Assert.Equal("old", File.ReadAllText(Path.Combine(collector.Backup, Defs.CollectorExeName)));
        }
        else
        {
            Assert.Empty(tx.Rollback([]).Failed);
            Assert.Equal("old", File.ReadAllText(installed));
            Assert.Equal("data", File.ReadAllText(At("collector/local.txt")));
        }
    }

    [Fact]
    public void RollbackPreservesUnknownFilesAddedToNewLiveCollector()
    {
        Write("collector/" + Defs.CollectorExeName, "old");
        var staged = Write("work/staged/" + Defs.CollectorExeName, "new");
        var tx = Transaction();
        var collector = new InstallFile(At("collector"), Path.GetDirectoryName(staged)!, At("work/snapshot"), true);
        collector.Snapshot(tx);
        collector.Swap(tx, () => true);
        var unknown = Write("collector/local.txt", "data");

        Assert.Equal(At("work"), tx.Rollback([]).RetainedBackup);
        Assert.True(collector.UndoFailed);
        Assert.Equal("data", File.ReadAllText(unknown));
        Assert.Equal("old", File.ReadAllText(Path.Combine(collector.Backup, Defs.CollectorExeName)));
    }

    [Fact]
    public void RollbackRestoresLinksThenStopsNewServiceBeforeRestoringFilesAndRestartingOldService()
    {
        var tx = Transaction();
        var app = Write("NetPeek.exe", "old app");
        var oldLink = Write("links/NetPeek.lnk", "old link");
        var linkBackup = Write("work/link-backup", "old link");
        var newLink = Write("work/new-link", "new link");
        tx.TrackScratch(linkBackup);
        tx.TrackScratch(newLink);
        var newApp = Write("work/new-app", "new app");
        var file = new InstallFile(app, newApp, At("work/app-backup"), false);
        file.Snapshot(tx);
        var stopped = false;
        var order = new List<string>();
        tx.Record("old service", () =>
        {
            Assert.Equal("old app", File.ReadAllText(app));
            order.Add("old service");
        });
        file.Swap(tx, () => stopped);
        tx.Record("new service", () =>
        {
            Assert.Equal("new app", File.ReadAllText(app));
            Assert.Equal("old link", File.ReadAllText(oldLink));
            stopped = true;
            order.Add("new service");
        });
        InstallShortcut.CopyOver(newLink, oldLink);
        tx.Record("link", () => InstallShortcut.CopyOver(linkBackup, oldLink));
        tx.Record("registration", () => order.Add("registration"));

        var result = tx.Rollback([]);

        Assert.Empty(result.Failed);
        Assert.Equal(new[] { "registration", "new service", "old service" }, order);
    }

    [Fact]
    public void FailedServiceStopRetainsBackupsAndDoesNotSwitchLiveFiles()
    {
        var tx = Transaction();
        var app = Write("NetPeek.exe", "old app");
        var file = new InstallFile(app, Write("work/new-app", "new app"), At("work/app-backup"), false);
        file.Snapshot(tx);
        file.Swap(tx, () => false);
        tx.Record("service", () => throw new IOException("operation failed"));
        var metadataRestored = false;
        tx.Record("metadata", () => metadataRestored = true);

        var result = tx.Rollback([]);

        Assert.True(metadataRestored);
        Assert.Contains("service", result.Failed);
        Assert.True(file.UndoFailed);
        Assert.Equal("new app", File.ReadAllText(app));
        Assert.Equal("old app", File.ReadAllText(file.Backup));
        Assert.Equal(At("work"), result.RetainedBackup);
    }

    [Fact]
    public void BeforeAnyMutationRollbackDoesNotReportRestoration()
    {
        var tx = Transaction();
        var result = tx.Rollback([]);
        Assert.Equal(0, result.Restored);
        Assert.Empty(result.Failed);
        Assert.Null(result.RetainedBackup);
    }

    [Fact]
    public void IrreversibleMsiAttemptKeepsBackupEvenWhenRecordedUndoSucceeds()
    {
        var tx = Transaction();
        var backup = Write("work/old-msi-app", "old app");
        tx.Note("MSI is outside this transaction", retainBackup: true);
        tx.Record("new registration", () => { });

        var result = tx.Rollback([]);

        Assert.Empty(result.Failed);
        Assert.Equal(1, result.Restored);
        Assert.Single(result.Notes);
        Assert.Equal(At("work"), result.RetainedBackup);
        Assert.Equal("old app", File.ReadAllText(backup));
    }

    [Fact]
    public void StartRequiresSuccessAndAConfirmedRunningState()
    {
        var called = false;
        Assert.Throws<InvalidOperationException>(() => Svc.VerifyStart((false, "start failed"), () => called = true));
        Assert.False(called);
        Assert.Throws<InvalidOperationException>(() => Svc.VerifyStart((true, ""),
            () => Svc.WaitForState(() => Svc.State.StartPending, Svc.State.Running, 0)));
        Assert.Throws<InvalidOperationException>(() => Svc.VerifyStart((true, ""),
            () => Svc.WaitForState(() => Svc.State.Stopped, Svc.State.Running, 1000)));
        Svc.VerifyStart((true, ""), () => Svc.WaitForState(() => Svc.State.Running, Svc.State.Running, 0));
    }

    [Fact]
    public void VolumeQueriesUseExistingAncestorOfNotYetCreatedSubdirectory()
    {
        var parent = Directory.CreateDirectory(At("target"));
        var missing = Path.Combine(parent.FullName, "missing", "NetPeek");
        Assert.Equal(parent.FullName, InstallVolume.FindExistingDirectory(missing, InstallVolume.ReadAttributes));
        var expected = InstallVolume.Query(parent.FullName);
        var actual = InstallVolume.Query(missing);
        Assert.Equal(expected.Root, actual.Root);
        Assert.Equal(expected.Format, actual.Format);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void FileInTargetHierarchyIsNotTreatedAsMissing()
    {
        var file = Write("not-a-directory", "file");
        Assert.Throws<IOException>(() => InstallVolume.FindExistingDirectory(Path.Combine(file, "NetPeek"),
            p => p == file ? FileAttributes.Normal : null));
    }

    private InstallTransaction Transaction() => new() { Workspace = Directory.CreateDirectory(At("work")).FullName };
    private string At(string name) => Path.GetFullPath(Path.Combine(_root.FullName, name));
    private string Write(string name, string data)
    {
        var path = At(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, data);
        return path;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
