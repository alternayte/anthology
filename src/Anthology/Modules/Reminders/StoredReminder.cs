using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Anthology.Modules.Reminders;

public sealed class StoredReminder
{
    public Guid Id { get; set; }
    public string Text { get; set; } = default!;
    public DateTimeOffset StoredAt { get; set; }
}

internal sealed class StoredReminderConfiguration : IEntityTypeConfiguration<StoredReminder>
{
    public void Configure(EntityTypeBuilder<StoredReminder> builder)
    {
        builder.ToTable("stored_reminders", "public");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Text).IsRequired();
        builder.Property(e => e.StoredAt).IsRequired();
    }
}
