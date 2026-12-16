using Mars.Data.Contexts;
using Mars.Data.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Mars.Data.InMemory;

public class MarsDbContextInMemoryFactory(DatabaseConnectionOpt connectionOpt) : IMarsDbContextFactory
{
    private readonly object _optionsLock = new();
    private DbContextOptions<MarsDbContext>? _options;

    public void OptionsBuilderAction(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseInMemoryDatabase(connectionOpt.ConnectionString);

        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(new MarsDbContextOptionExtension(this));

        //optionsBuilder.EnableDetailedErrors();
    }

    public MarsDbContext CreateInstance()
    {
        return new MarsDbContext(GetOptions());
    }

    private DbContextOptions<MarsDbContext> GetOptions()
    {
        if (_options is not null) return _options;

        lock (_optionsLock)
        {
            if (_options is null)
            {
                var optionsBuilder = new DbContextOptionsBuilder<MarsDbContext>();
                OptionsBuilderAction(optionsBuilder);
                _options = optionsBuilder.Options;
            }
            return _options;
        }
    }

    public void OnModelCreating(ModelBuilder builder)
    {
        builder.ApplyConfigurationsFromAssembly(GetType().Assembly);
    }
}
