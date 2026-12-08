using Microsoft.EntityFrameworkCore;

namespace Etl.Core.Tests.TestDoubles;

/// <summary>A minimal entity + DbContext used only to give EntityTableMap something real to
/// read. Configured against a SQL Server provider but never actually opened -- EF only needs
/// the model, built entirely from OnModelCreating, to answer schema/column questions.</summary>
public sealed class TestEntity
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>A keyless entity -- mirrors a real error-redirect destination table, which never has a
/// resolvable key either (see RedirectingSqlSinkTests's own doc comment for why that matters).</summary>
public sealed class TestErrorEntity
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int ErrorCode { get; set; }
}

public sealed class TestDbContext() : DbContext(
    new DbContextOptionsBuilder<TestDbContext>()
        .UseSqlServer("Server=(local);Database=Fake;Trusted_Connection=True;TrustServerCertificate=True;")
        .Options)
{
    public DbSet<TestEntity> TestEntities => Set<TestEntity>();
    public DbSet<TestErrorEntity> TestErrorEntities => Set<TestErrorEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TestEntity>(entity =>
        {
            entity.ToTable("TestEntity", "dbo");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired();
        });

        modelBuilder.Entity<TestErrorEntity>(entity =>
        {
            entity.ToTable("TestErrorEntity", "dbo");
            entity.HasNoKey();
            entity.Property(e => e.Name).HasMaxLength(50).IsRequired();
        });
    }
}
