using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.SqlClient;
namespace RailFlow.Live.Services;
public sealed class MaintenanceWorker(IServiceScopeFactory scopeFactory,ILogger<MaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(20));
        while(!stoppingToken.IsCancellationRequested)
        {
            try {
                using var scope=scopeFactory.CreateScope();
                var repo=scope.ServiceProvider.GetRequiredService<RailRepository>();
                await repo.ExpireHolds(stoppingToken);
                await DispatchOutbox(scope.ServiceProvider.GetRequiredService<SqlDb>(),stoppingToken);
            }catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested) {break;}
            catch(Exception ex){logger.LogError(ex,"Maintenance worker iteration failed");}
            try {if(!await timer.WaitForNextTickAsync(stoppingToken))break;}
            catch(OperationCanceledException) {break;}
        }
    }
    private async Task DispatchOutbox(SqlDb db,CancellationToken ct)
    {
        // Development notification consumer: safely claims events across workers.
        // Production: publish to a durable broker and persist delivery acknowledgements.
        await using var cn=await db.OpenAsync(ct);
        await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(ct);
        try {
            await using var cmd=cn.Command("""
             ;WITH pending AS (SELECT TOP(20) * FROM dbo.Outbox WITH(UPDLOCK,READPAST,ROWLOCK)
                 WHERE ProcessedUtc IS NULL ORDER BY Id)
             UPDATE pending SET ProcessedUtc=SYSUTCDATETIME(), Attempts=Attempts+1
             OUTPUT inserted.Id,inserted.EventType,inserted.Payload;
             """,tx);
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            var count=0;
            while(await rd.ReadAsync(ct)) {count++;logger.LogInformation("Processed outbox event {EventId} ({Type})",rd.GetInt64(0),rd.GetString(1));}
            await rd.CloseAsync();await tx.CommitAsync(ct);
            if(count>0)logger.LogInformation("Outbox dispatched {Count} events",count);
        }catch {await tx.RollbackAsync(CancellationToken.None);throw;}
    }
}
