using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Anthology.Modules.Notes;

public sealed class NoteQueueEntry
{
    public Guid Id { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTimeOffset QueuedAt { get; set; }
}

public sealed class StoredNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTimeOffset StoredAt { get; set; }
}

internal sealed class NoteQueueEntryConfiguration : IEntityTypeConfiguration<NoteQueueEntry>
{
    public void Configure(EntityTypeBuilder<NoteQueueEntry> builder)
    {
        builder.ToTable("note_queue", "public");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Text).IsRequired();
        builder.Property(e => e.QueuedAt).HasDefaultValueSql("now()");
    }
}

internal sealed class StoredNoteConfiguration : IEntityTypeConfiguration<StoredNote>
{
    public void Configure(EntityTypeBuilder<StoredNote> builder)
    {
        builder.ToTable("stored_notes", "public");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Text).IsRequired();
        builder.Property(e => e.StoredAt).IsRequired();
    }
}
