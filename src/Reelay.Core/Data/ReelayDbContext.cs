using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Reelay.Core.Entities;

namespace Reelay.Core.Data;

/// <remarks>
/// <see cref="Setting.Value"/> is stored encrypted when <see cref="Setting.IsSecret"/>; only ISettingsStore
/// reads/writes the Settings table and does the encryption (ISecretProtector).
/// </remarks>
public class ReelayDbContext(DbContextOptions<ReelayDbContext> options) : DbContext(options)
{
    public DbSet<MediaRequest> Requests => Set<MediaRequest>();
    public DbSet<DownloadJob> Jobs => Set<DownloadJob>();
    public DbSet<ProviderAttempt> Attempts => Set<ProviderAttempt>();
    public DbSet<ProviderState> ProviderStates => Set<ProviderState>();
    public DbSet<MediaSourceCacheEntry> SourceCache => Set<MediaSourceCacheEntry>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<ExtensionRepository> ExtensionRepositories => Set<ExtensionRepository>();
    public DbSet<InstalledExtension> InstalledExtensions => Set<InstalledExtension>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // SQLite can't order/compare DateTimeOffset; store as ISO-8601 text sortable as long as everything is UTC.
        builder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToStringConverterUtc>();
        builder.Properties<DateTimeOffset?>().HaveConversion<DateTimeOffsetToStringConverterUtc>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        var csv = new ValueComparer<List<string>>(
            (x, y) => x!.SequenceEqual(y!),
            v => v.Aggregate(0, (h, s) => HashCode.Combine(h, s.GetHashCode())),
            v => v.ToList());
        var csvConversion = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<List<string>, string>(
            v => string.Join(',', v), v => v.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList());

        b.Entity<MediaRequest>(e =>
        {
            e.ToTable("MediaRequests");
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Source).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.AllowedProviderKeys)
                .HasConversion(v => string.Join(',', v), v => v.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList())
                .Metadata.SetValueComparer(csv);
            e.HasMany(x => x.Jobs).WithOne(x => x.Request).HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.Source, x.ExternalId });
        });

        b.Entity<DownloadJob>(e =>
        {
            e.ToTable("DownloadJobs");
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.HasIndex(x => new { x.Status, x.NotBefore });
        });

        b.Entity<ProviderAttempt>(e =>
        {
            e.ToTable("ProviderAttempts");
            e.Property(x => x.Stage).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Outcome).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Detail).HasMaxLength(500);
            e.HasIndex(x => new { x.ProviderKey, x.At });
            e.HasIndex(x => x.JobId);
        });

        b.Entity<ProviderState>(e =>
        {
            e.ToTable("ProviderStates");
            e.HasKey(x => x.Key);
        });

        b.Entity<MediaSourceCacheEntry>(e =>
        {
            e.ToTable("MediaSourceCache");
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Availability).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.SubtitleLanguages)
                .HasConversion(v => string.Join(',', v), v => v.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList())
                .Metadata.SetValueComparer(csv);
            e.HasIndex(x => new { x.ProviderKey, x.Kind, x.TmdbId, x.Season, x.Episode }).IsUnique();
        });

        b.Entity<Setting>(e =>
        {
            e.ToTable("Settings");
            e.HasKey(x => x.Key);
        });

        b.Entity<ApiKey>(e =>
        {
            e.ToTable("ApiKeys");
            e.HasIndex(x => x.KeyHash).IsUnique();
        });

        b.Entity<ExtensionRepository>(e =>
        {
            e.ToTable("ExtensionRepositories");
            e.Property(x => x.BaseUrl).HasMaxLength(2000);
            e.Property(x => x.SourceUrl).HasMaxLength(2000);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.KeyId).HasMaxLength(100);
            e.Property(x => x.NextKeyId).HasMaxLength(100);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.HasIndex(x => x.BaseUrl).IsUnique();
        });

        b.Entity<InstalledExtension>(e =>
        {
            e.ToTable("InstalledExtensions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Version).HasMaxLength(100);
            e.Property(x => x.Assembly).HasMaxLength(200);
            e.Property(x => x.Hosts).HasConversion(csvConversion).Metadata.SetValueComparer(csv);
            e.Property(x => x.ProviderKeys).HasConversion(csvConversion).Metadata.SetValueComparer(csv);
            e.HasOne(x => x.Repository).WithMany().HasForeignKey(x => x.RepositoryId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

/// <summary>Stores DateTimeOffset as UTC round-trip text so SQLite can sort and compare it.</summary>
internal sealed class DateTimeOffsetToStringConverterUtc() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, string>(
    v => v.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"),
    v => DateTimeOffset.Parse(v, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal));
