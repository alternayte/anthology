using Anthology.Modules.Notes;
using Microsoft.EntityFrameworkCore;

namespace Anthology.Workers;

public sealed class NoteQueueWorker(IServiceScopeFactory scopeFactory, ILogger<NoteQueueWorker> log)
    : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessQueueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error in note queue worker");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NotesDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var queued = await db
            .NoteQueue.FromSqlRaw(
                """
                SELECT id, text, queued_at
                FROM public.note_queue
                ORDER BY queued_at
                FOR UPDATE SKIP LOCKED
                """
            )
            .ToListAsync(ct);

        if (queued.Count == 0)
        {
            await transaction.CommitAsync(ct);
            return;
        }

        var ids = queued.Select(e => e.Id).ToList();
        var storedIds = (
            await db
                .StoredNotes.AsNoTracking()
                .Where(n => ids.Contains(n.Id))
                .Select(n => n.Id)
                .ToListAsync(ct)
        ).ToHashSet();

        var storedAt = DateTimeOffset.UtcNow;
        foreach (var entry in queued)
        {
            if (!storedIds.Contains(entry.Id))
            {
                db.StoredNotes.Add(
                    new StoredNote
                    {
                        Id = entry.Id,
                        Text = entry.Text,
                        StoredAt = storedAt,
                    }
                );
            }

            db.NoteQueue.Remove(entry);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
