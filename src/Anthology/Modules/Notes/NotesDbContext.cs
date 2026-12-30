using Microsoft.EntityFrameworkCore;

namespace Anthology.Modules.Notes;

public sealed class NotesDbContext(DbContextOptions<NotesDbContext> options) : DbContext(options)
{
    public DbSet<QueuedNote> NoteQueue => Set<QueuedNote>();
    public DbSet<StoredNote> StoredNotes => Set<StoredNote>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("public");
        modelBuilder.ApplyConfiguration(new QueuedNoteConfiguration());
        modelBuilder.ApplyConfiguration(new StoredNoteConfiguration());
    }
}
