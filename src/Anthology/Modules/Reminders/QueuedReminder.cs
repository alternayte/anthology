using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Anthology.Modules.Reminders;

public sealed class QueuedReminder
{
    public Guid Id { get; set; }
    public string Text { get; set; } = default!;
    public DateTimeOffset QueuedAt { get; set; }
}

internal sealed class QueuedReminderConfiguration : IEntityTypeConfiguration<QueuedReminder>
{
    public void Configure(EntityTypeBuilder<QueuedReminder> builder)
    {
        builder.ToTable("reminder_queue", "public");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Text).IsRequired();
        builder.Property(e => e.QueuedAt).HasDefaultValueSql("now()");
    }
}
