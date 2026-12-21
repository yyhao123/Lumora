using Shiguang.Infrastructure.Options;
using Xunit;

namespace Shiguang.Tests;

public sealed class DataDirectoryMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"shiguang-extdata-{Guid.NewGuid():N}");
    private string Legacy => Path.Combine(_root, "internal", "Shiguang");
    private string Target => Path.Combine(_root, "external", "files", "Shiguang");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void SeedLegacy()
    {
        Directory.CreateDirectory(Path.Combine(Legacy, "attachments", "entry1"));
        File.WriteAllText(Path.Combine(Legacy, "shiguang.db"), "db-bytes");
        File.WriteAllText(Path.Combine(Legacy, "shiguang.db-wal"), "wal");
        File.WriteAllText(Path.Combine(Legacy, "language.json"), "{}");
        File.WriteAllText(
            Path.Combine(Legacy, "attachments", "entry1", "a.png"), "png");
    }

    [Fact]
    public void MigratesWholeTreeAndDeletesInternal()
    {
        SeedLegacy();

        var effective = DataDirectoryMigration.MigrateIfNeeded(Legacy, Target);

        Assert.Equal(Path.GetFullPath(Target), effective);
        Assert.Equal("db-bytes", File.ReadAllText(Path.Combine(Target, "shiguang.db")));
        Assert.Equal("wal", File.ReadAllText(Path.Combine(Target, "shiguang.db-wal")));
        Assert.Equal(
            "png",
            File.ReadAllText(Path.Combine(Target, "attachments", "entry1", "a.png")));
        Assert.True(File.Exists(
            Path.Combine(Target, DataDirectoryMigration.MigratedMarkerFileName)));
        Assert.False(Directory.Exists(Legacy));
    }

    [Fact]
    public void FreshInstallStartsAtTarget()
    {
        var effective = DataDirectoryMigration.MigrateIfNeeded(Legacy, Target);

        Assert.Equal(Path.GetFullPath(Target), effective);
        Assert.True(Directory.Exists(Target));
    }

    [Fact]
    public void ExistingTargetDatabaseWinsAndInternalIsUntouched()
    {
        SeedLegacy();
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "shiguang.db"), "external-db");

        var effective = DataDirectoryMigration.MigrateIfNeeded(Legacy, Target);

        Assert.Equal(Path.GetFullPath(Target), effective);
        Assert.Equal(
            "external-db", File.ReadAllText(Path.Combine(Target, "shiguang.db")));
        Assert.True(File.Exists(Path.Combine(Legacy, "shiguang.db")));
    }

    [Fact]
    public void MarkerRetriesInternalDeleteOnNextLaunch()
    {
        SeedLegacy();
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "shiguang.db"), "db-bytes");
        File.WriteAllText(
            Path.Combine(Target, DataDirectoryMigration.MigratedMarkerFileName), "x");

        var effective = DataDirectoryMigration.MigrateIfNeeded(Legacy, Target);

        Assert.Equal(Path.GetFullPath(Target), effective);
        Assert.False(Directory.Exists(Legacy));
    }

    [Fact]
    public void SameDirectoryIsNoOp()
    {
        SeedLegacy();
        Assert.Equal(
            Path.GetFullPath(Legacy),
            DataDirectoryMigration.MigrateIfNeeded(Legacy, Legacy));
        Assert.True(File.Exists(Path.Combine(Legacy, "shiguang.db")));
    }

    [Fact]
    public void NonDatabaseTargetContentIsMovedAsideNotDeleted()
    {
        SeedLegacy();
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "stray.txt"), "keep-me");

        var effective = DataDirectoryMigration.MigrateIfNeeded(Legacy, Target);

        Assert.Equal(Path.GetFullPath(Target), effective);
        Assert.Equal("db-bytes", File.ReadAllText(Path.Combine(Target, "shiguang.db")));
        var aside = Directory.GetDirectories(
            Path.GetDirectoryName(Target)!, "Shiguang.pre-migration-*");
        Assert.Single(aside);
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(aside[0], "stray.txt")));
    }
}
