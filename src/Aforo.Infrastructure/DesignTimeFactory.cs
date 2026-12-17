using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Aforo.Infrastructure;

/// <summary>Lets <c>dotnet ef</c> build the model without starting the app (SQLite, local-lite).</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<AforoDb>
{
    public AforoDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AforoDb>().UseSqlite("Data Source=design-time.db").Options);
}

/// <summary>The SQL Server model for <c>dotnet ef --context SqlServerAforoDb</c>; it never connects.</summary>
public sealed class SqlServerDesignTimeFactory : IDesignTimeDbContextFactory<SqlServerAforoDb>
{
    public SqlServerAforoDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqlServerAforoDb>().UseSqlServer("Server=design-time;Database=aforo;TrustServerCertificate=True").Options);
}
