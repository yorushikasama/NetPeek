using Xunit;

namespace NetPeek.Installer;

public sealed class UninstallFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("NetPeek.Uninstall.").FullName;

    [Fact]
    public void RemoveBinariesPreservesUnknownFilesAndIndependentDownload()
    {
        var app = Write("install", Defs.AppExeName);
        var collector = Write("install", Defs.CollectorExeRelPath);
        var setup = Write("install", Defs.SetupExeName);
        var independent = Write("downloads", Defs.SetupExeName);
        var unknown = Write("install", "notes.txt");
        var unknownCollector = Write("install", Defs.CollectorRelDir, "local", "notes.txt");

        UninstallFiles.RemoveBinaries(Path.Combine(_root, "install"));

        Assert.False(File.Exists(app));
        Assert.False(File.Exists(collector));
        Assert.All(new[] { setup, independent, unknown, unknownCollector }, p => Assert.Equal("keep", File.ReadAllText(p)));
    }

    [Fact]
    public void RemoveBinariesRemovesEmptyDirectoriesAndIsRepeatable()
    {
        Write("install", Defs.AppExeName);
        Write("install", Defs.CollectorExeRelPath);
        Write("install", Defs.SetupExeName);
        var install = Path.Combine(_root, "install");

        UninstallFiles.RemoveBinaries(install);
        UninstallFiles.RemoveBinaries(install);
        Assert.True(File.Exists(Path.Combine(install, Defs.SetupExeName)));
        var volume = InstallVolume.Resolve(install).Id;
        UninstallFiles.RemoveSetupCopy(install, volume);
        UninstallFiles.RemoveSetupCopy(install, volume);

        Assert.False(Directory.Exists(install));
    }

    [Fact]
    public void SetupFinalizationDeletesOnlyRegisteredCopy()
    {
        var setup = Write("install", Defs.SetupExeName);
        var differentName = Write("install", "another-setup.exe");
        var nested = Write("install", "subdir", Defs.SetupExeName);
        var independent = Write("downloads", Defs.SetupExeName);
        var install = Path.Combine(_root, "install");

        UninstallFiles.RemoveSetupCopy(install, InstallVolume.Resolve(install).Id);

        Assert.False(File.Exists(setup));
        Assert.All(new[] { differentName, nested, independent }, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void DeletionChecksVolumeOfActuallyOpenedFile()
    {
        var app = Write("install", Defs.AppExeName);
        Assert.Throws<IOException>(() => UninstallFiles.RemoveBinaries(Path.Combine(_root, "install"), Guid.NewGuid()));
        Assert.Equal("keep", File.ReadAllText(app));
    }

    [Fact]
    public void RemoveShortcutsPreservesOtherItemsAndRemovesEmptyGroup()
    {
        var app = Write("programs", "NetPeek", "NetPeek.lnk");
        var uninstall = Write("programs", "NetPeek", "\u5378\u8f7d NetPeek.lnk");
        var desktopLink = Write("desktop", "NetPeek.lnk");
        var other = Write("programs", "NetPeek", "other.lnk");
        var desktopOther = Write("desktop", "other.lnk");
        var programs = Path.Combine(_root, "programs");
        var desktop = Path.Combine(_root, "desktop");

        UninstallFiles.RemoveAppShortcuts(programs, desktop);
        Assert.True(File.Exists(uninstall));
        UninstallFiles.RemoveUninstallShortcut(programs);

        Assert.All(new[] { app, uninstall, desktopLink }, p => Assert.False(File.Exists(p)));
        Assert.All(new[] { other, desktopOther }, p => Assert.Equal("keep", File.ReadAllText(p)));
        File.Delete(other);
        UninstallFiles.RemoveUninstallShortcut(programs);
        Assert.False(Directory.Exists(Path.Combine(programs, "NetPeek")));
        Assert.True(Directory.Exists(programs));
    }

    [Fact]
    public void ExplicitUserDataCleanupRemovesOnlyTheProductDataTree()
    {
        Write("profile", Defs.AppDataDirName, "cache", "data");
        var other = Write("profile", "other-app", "history.db");
        var profile = Path.Combine(_root, "profile");

        UninstallFiles.RemoveUserData(profile);

        Assert.False(Directory.Exists(Path.Combine(profile, Defs.AppDataDirName)));
        Assert.Equal("keep", File.ReadAllText(other));
    }

    [Fact]
    public void RemoveFileCanUnlinkOwnedCopyWithAnOpenSharedHandle()
    {
        var path = Write("install", Defs.SetupExeName);
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        Assert.True(UninstallFiles.RemoveFile(path));

        Assert.False(File.Exists(path));
        Assert.Equal((int)'k', reader.ReadByte());
    }

    [Fact]
    public void DoesNotTreatDirectoryAtKnownFilePathAsAFile()
    {
        var contents = Write("install", Defs.AppExeName, "unknown.txt");
        Assert.Throws<IOException>(() => UninstallFiles.RemoveBinaries(Path.Combine(_root, "install"), null));
        Assert.Equal("keep", File.ReadAllText(contents));
    }

    [Theory]
    [InlineData("volume-offline")]
    [InlineData("service-stop")]
    [InlineData("service-delete")]
    [InlineData("binaries")]
    [InlineData("app-links")]
    [InlineData("data")]
    [InlineData("autostart")]
    [InlineData("registration")]
    public void RequiredFailurePreservesBothEntriesAndSetupCopyForRetry(string failAt)
    {
        var setup = Write("install", Defs.SetupExeName);
        var app = Write("install", Defs.AppExeName);
        var link = Write("programs", "NetPeek", "\u5378\u8f7d NetPeek.lnk");
        var key = true;
        var fail = true;
        void Step(string name, Action? work = null)
        {
            if (fail && failAt == name) throw new IOException(name);
            work?.Invoke();
        }
        var operations = new UninstallFlow.Operations(
            () => Step("volume-offline"), () => Step("service-stop"), () => Step("service-delete"),
            () => Step("binaries", () => UninstallFiles.RemoveBinaries(Path.GetDirectoryName(app)!)),
            () => Step("app-links"), () => Step("data"), () => Step("autostart"),
            () => Step("registration", () => key = false),
            () => UninstallFiles.RemoveFile(link), () => UninstallFiles.RemoveFile(setup));

        Assert.Equal(failAt, Assert.Throws<IOException>(() => UninstallFlow.RunCleanup(operations)).Message);
        Assert.True(key);
        Assert.True(File.Exists(link));
        Assert.True(File.Exists(setup));

        fail = false;
        Assert.Null(UninstallFlow.RunCleanup(operations));
        Assert.False(key);
        Assert.False(File.Exists(link));
        Assert.False(File.Exists(setup));
    }

    [Fact]
    public void VolumeIsCheckedAgainAfterServiceStopAndBeforeCleanup()
    {
        var events = new List<string>();
        var volumePresent = true;
        var ops = new UninstallFlow.Operations(
            () => { if (!volumePresent) throw new IOException("volume changed"); },
            () => { events.Add("stop"); volumePresent = false; }, () => events.Add("delete"),
            () => events.Add("binaries"), () => events.Add("app-links"), () => events.Add("data"),
            () => events.Add("autostart"), () => events.Add("registry"), () => events.Add("link"), () => events.Add("copy"));

        Assert.Throws<IOException>(() => UninstallFlow.RunCleanup(ops));
        Assert.Equal(new[] { "stop" }, events);
    }

    [Fact]
    public void LockedSetupAfterCommitIsOnlyAWarning()
    {
        var setup = Write("install", Defs.SetupExeName);
        using var locked = File.Open(setup, FileMode.Open, FileAccess.Read, FileShare.Read);
        var key = true;
        Action skip = () => { };
        var ops = new UninstallFlow.Operations(skip, skip, skip, skip, skip, skip, skip,
            () => key = false, skip, () => UninstallFiles.RemoveFile(setup));

        Assert.Contains("安装器副本未能清理", UninstallFlow.RunCleanup(ops));
        Assert.False(key);
        Assert.True(File.Exists(setup));
    }

    [Fact]
    public void RegisteredVolumeIsRequiredEvenIfLegacyEvidenceWouldMatch()
    {
        var expected = Guid.NewGuid();
        var current = new InstallVolume.Identity(@"D:\", Guid.NewGuid(), 3);
        bool UnexpectedEvidence(Guid _) => throw new InvalidOperationException("must not consult legacy evidence");
        void UnexpectedWrite(Guid _) => throw new InvalidOperationException("must not overwrite registration");

        Assert.Contains("另一个卷", Assert.Throws<IOException>(() => UninstallFlow.ValidateRegistration(@"D:\NetPeek",
            expected.ToString("D"), _ => current, UnexpectedEvidence, UnexpectedWrite)).Message);
        Assert.Contains("无法确认原安装卷", Assert.Throws<IOException>(() => UninstallFlow.ValidateRegistration(@"D:\NetPeek",
            expected.ToString("D"), _ => throw new DirectoryNotFoundException(), UnexpectedEvidence, UnexpectedWrite)).Message);
        Assert.Contains("GUID 无效", Assert.Throws<IOException>(() => UninstallFlow.ValidateRegistration(@"D:\NetPeek",
            "", _ => current, UnexpectedEvidence, UnexpectedWrite)).Message);
    }

    [Theory]
    [InlineData(@"D:\", 3, true, true)]
    [InlineData(@"D:\", 3, false, false)]
    [InlineData(@"D:\", 2, true, false)]
    [InlineData(@"D:\mounted\", 3, true, false)]
    public void LegacyEnrollmentRequiresFixedDriveAndStrongEvidence(string root, uint driveType, bool evidence, bool allowed)
    {
        var volume = new InstallVolume.Identity(root, Guid.NewGuid(), driveType);
        Guid? stored = null;
        var install = Path.Combine(root, "NetPeek");
        Guid Enroll() => UninstallFlow.ValidateRegistration(install, null, _ => volume, _ => evidence, id => stored = id);

        if (!allowed)
        {
            Assert.Throws<IOException>(() => Enroll());
            Assert.Null(stored);
            return;
        }

        Assert.Equal(volume.Id, Enroll());
        Assert.Equal(volume.Id, stored);
        Assert.Equal(volume.Id, UninstallFlow.ValidateRegistration(install, stored!.Value.ToString("D"),
            _ => volume, _ => false, _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void LegacyFileEvidenceRejectsMissingOwnedFilesAndDirectories()
    {
        Write("install", Defs.AppExeName);
        Write("install", Defs.CollectorExeRelPath);
        var install = Path.Combine(_root, "install");
        var volume = InstallVolume.Resolve(install).Id;
        Assert.False(UninstallFiles.HasLegacyFiles(install, volume));
        Assert.True(Directory.CreateDirectory(Path.Combine(install, Defs.SetupExeName)).Exists);
        Assert.False(UninstallFiles.HasLegacyFiles(install, volume));
        Directory.Delete(Path.Combine(install, Defs.SetupExeName));
        Write("install", Defs.SetupExeName);
        Assert.True(UninstallFiles.HasLegacyFiles(install, volume));
    }

    private string Write(params string[] segments)
    {
        var path = Path.Combine(_root, Path.Combine(segments));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "keep");
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
