using System.Data;
using Anthology.Modules.Reminders;
using Microsoft.EntityFrameworkCore.Storage;

namespace Anthology.Workers;

public sealed class ReminderQueueWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<ReminderQueueWorker> log
) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var moved = await MoveQueuedRemindersAsync(stoppingToken);
                if (moved == 0)
                    await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error in reminder queue worker, retrying in 1s");
                await Task.Delay(PollInterval, stoppingToken);
            }
        }
    }

    internal async Task<int> MoveQueuedRemindersAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RemindersDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(ct);
        var dbTransaction = transaction.GetDbTransaction();

        var queued = new List<(Guid Id, string Text)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = dbTransaction;
            select.CommandText =
                "SELECT id, text FROM public.reminder_queue ORDER BY queued_at FOR UPDATE SKIP LOCKED";
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                queued.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        foreach (var reminder in queued)
        {
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = dbTransaction;
                insert.CommandText =
                    "INSERT INTO public.stored_reminders (id, text, stored_at) VALUES (@id, @text, now()) ON CONFLICT (id) DO NOTHING";

                var idParameter = insert.CreateParameter();
                idParameter.ParameterName = "id";
                idParameter.Value = reminder.Id;
                insert.Parameters.Add(idParameter);

                var textParameter = insert.CreateParameter();
                textParameter.ParameterName = "text";
                textParameter.Value = reminder.Text;
                insert.Parameters.Add(textParameter);

                await insert.ExecuteNonQueryAsync(ct);
            }

            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = dbTransaction;
                delete.CommandText = "DELETE FROM public.reminder_queue WHERE id = @id";

                var idParameter = delete.CreateParameter();
                idParameter.ParameterName = "id";
                idParameter.Value = reminder.Id;
                delete.Parameters.Add(idParameter);

                await delete.ExecuteNonQueryAsync(ct);
            }
        }

        await transaction.CommitAsync(ct);
        return queued.Count;
    }
}
