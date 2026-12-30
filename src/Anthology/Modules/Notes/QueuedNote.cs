using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Anthology.Modules.Notes;

public sealed class QueuedNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = default!;
    public DateTimeOffset QueuedAt { get; set; }
}

internal sealed class QueuedNoteConfiguration : IEntityTypeConfiguration<QueuedNote>
{
    public void Configure(EntityTypeBuilder<QueuedNote> builder)
    {
        builder.ToTable("note_queue", "public");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Text).IsRequired();
        builder.Property(e => e.QueuedAt).HasDefaultValueSql("now()");
    }
}
