using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Vigil.Infrastructure.Persistence;

/// <summary>Design-time factory for <c>dotnet ef</c> (generating migrations needs no running database).</summary>
public sealed class VigilDbContextFactory : IDesignTimeDbContextFactory<VigilDbContext>
{
    public VigilDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<VigilDbContext>()
            .UseNpgsql("Host=localhost;Database=vigildb_design", npgsql => npgsql.UseVector())
            .Options);
}
