using Microsoft.EntityFrameworkCore;

namespace Anthology.Modules.Notes;

public sealed class NotesDbContext(DbContextOptions<NotesDbContext> options) : DbContext(options)
{
    public DbSet<NoteQueueEntry> NoteQueue => Set<NoteQueueEntry>();
    public DbSet<StoredNote> StoredNotes => Set<StoredNote>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("public");
        modelBuilder.ApplyConfiguration(new NoteQueueEntryConfiguration());
        modelBuilder.ApplyConfiguration(new StoredNoteConfiguration());
    }
}
