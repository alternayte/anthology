using Microsoft.EntityFrameworkCore;

namespace Anthology.Modules.Reminders;

public sealed class RemindersDbContext(DbContextOptions<RemindersDbContext> options)
    : DbContext(options)
{
    public DbSet<QueuedReminder> ReminderQueue => Set<QueuedReminder>();
    public DbSet<StoredReminder> StoredReminders => Set<StoredReminder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("public");
        modelBuilder.ApplyConfiguration(new QueuedReminderConfiguration());
        modelBuilder.ApplyConfiguration(new StoredReminderConfiguration());
    }
}
