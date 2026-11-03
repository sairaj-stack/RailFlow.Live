using System.Data;
using System.Security.Claims;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Identity;
using RailFlow.Live.Models;

namespace RailFlow.Live.Services;

public sealed class RailRepository(SqlDb db, IConfiguration config)
{
    private int HoldSeconds => Math.Clamp(config.GetValue("Booking:HoldSeconds",300),60,900);
    private int MaxPassengers => Math.Clamp(config.GetValue("Booking:MaxPassengers",6),1,6);

    public async Task<object> Stations(CancellationToken ct)
    {
        var rows = new List<object>();
        await using var cn = await db.OpenAsync(ct);
        await using var cmd = cn.Command("SELECT Id, Code, Name, City FROM dbo.Stations ORDER BY Name");
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct)) rows.Add(new { id=rd.GetInt32(0), code=rd.GetString(1), name=rd.GetString(2), city=rd.GetString(3) });
        return rows;
    }
    public async Task<object> Search(int originId, int destinationId, DateOnly date, CancellationToken ct)
    {
        if (originId == destinationId || date < DateOnly.FromDateTime(DateTime.UtcNow) || date > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(120)))
            throw new BookingException("INVALID_SEARCH","Select different stations and a valid travel date (within 120 days).",400);
        var rows = new List<object>();
        await using var cn = await db.OpenAsync(ct);
        const string sql = """
         SELECT s.Id,s.Number,s.Name,a.StopOrder,b.StopOrder,st1.Code,st2.Code,
            a.DepartureTime,b.ArrivalTime,sc.ClassCode,sc.FarePerSegment * (b.StopOrder-a.StopOrder) AS Fare,
            (SELECT COUNT(*) FROM dbo.Seats x WHERE x.ServiceId=s.Id AND x.ClassCode=sc.ClassCode
             AND NOT EXISTS (SELECT 1 FROM dbo.SeatClaims c WHERE c.SeatId=x.Id AND c.TravelDate=@date
              AND c.ServiceId=s.Id AND c.SegmentStart < b.StopOrder AND c.SegmentEnd > a.StopOrder
              AND (c.Status='Confirmed' OR (c.Status='Held' AND c.ExpiresUtc>SYSUTCDATETIME())))) AS Available
         FROM dbo.Services s
         JOIN dbo.ServiceStops a ON a.ServiceId=s.Id AND a.StationId=@from
         JOIN dbo.ServiceStops b ON b.ServiceId=s.Id AND b.StationId=@to AND b.StopOrder>a.StopOrder
         JOIN dbo.Stations st1 ON st1.Id=a.StationId
         JOIN dbo.Stations st2 ON st2.Id=b.StationId
         JOIN dbo.ServiceClasses sc ON sc.ServiceId=s.Id
         ORDER BY a.DepartureTime,s.Id,sc.ClassCode
         """;
        await using var cmd = cn.Command(sql).P("@date",date.ToDateTime(TimeOnly.MinValue)).P("@from",originId).P("@to",destinationId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) rows.Add(new {
            serviceId=rd.GetInt32(0), number=rd.GetString(1), name=rd.GetString(2), fromStop=rd.GetInt32(3), toStop=rd.GetInt32(4),
            fromCode=rd.GetString(5), toCode=rd.GetString(6), departure=rd.IsDBNull(7)?"--":rd.GetTimeSpan(7).ToString(@"hh\:mm"),
            arrival=rd.IsDBNull(8)?"--":rd.GetTimeSpan(8).ToString(@"hh\:mm"), travelClass=rd.GetString(9), fare=rd.GetDecimal(10), available=rd.GetInt32(11)
        });
        return rows;
    }
    public async Task<(Guid Id, string Name, string Email)?> Register(RegisterRequest req, CancellationToken ct)
    {
        if(req.Password.Length<10 || req.Password.Length>128 || req.Email.Length>254 || string.IsNullOrWhiteSpace(req.FullName))
            throw new BookingException("INVALID_REGISTRATION","Check name, email and password length (10-128).",400);
        var email = req.Email.Trim().ToLowerInvariant();
        var id=Guid.NewGuid();
        var hash=new PasswordHasher<object>().HashPassword(new object(),req.Password);
        await using var cn=await db.OpenAsync(ct);
        try {
            await using var cmd=cn.Command("INSERT dbo.Users(Id,Email,FullName,PasswordHash) VALUES(@id,@e,@n,@p)")
                .P("@id",id).P("@e",email).P("@n",req.FullName.Trim()).P("@p",hash);
            await cmd.ExecuteNonQueryAsync(ct);
        } catch(SqlException ex) when(ex.Number is 2601 or 2627) { throw new BookingException("ACCOUNT_EXISTS","Account already registered.",409); }
        return (id,req.FullName.Trim(),email);
    }
    public async Task<(Guid Id, string Name, string Email)?> Login(LoginRequest req,CancellationToken ct)
    {
        await using var cn=await db.OpenAsync(ct);
        await using var cmd=cn.Command("SELECT Id,FullName,Email,PasswordHash FROM dbo.Users WHERE Email=@e").P("@e",req.Email.Trim().ToLowerInvariant());
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        if(!await rd.ReadAsync(ct)) return null;
        var userId=rd.GetGuid(0);var name=rd.GetString(1);var email=rd.GetString(2);var hash=rd.GetString(3);
        var check=new PasswordHasher<object>().VerifyHashedPassword(new object(),hash,req.Password);
        return check==PasswordVerificationResult.Failed?null:(userId,name,email);
    }
    public async Task<BookingSummary> Hold(Guid userId, BookingRequest req, CancellationToken ct)
    {
        if (req.IdempotencyKey == Guid.Empty) throw new BookingException("INVALID_KEY","Idempotency key required.",400);
        if (req.Passengers is null || req.Passengers.Count<1 || req.Passengers.Count>MaxPassengers || req.Passengers.Any(p =>
            string.IsNullOrWhiteSpace(p.FullName) || p.FullName.Length>120 || p.Age is <1 or >120 || !new[]{"M","F","X"}.Contains(p.Gender)))
            throw new BookingException("INVALID_PASSENGERS","Provide 1-6 passengers with valid names, age and gender.",400);
        if (req.TravelDate < DateOnly.FromDateTime(DateTime.UtcNow) || req.TravelDate > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(120)) || req.FromStop>=req.ToStop)
            throw new BookingException("INVALID_JOURNEY","Invalid journey date or stops.",400);
        await using var cn=await db.OpenAsync(ct);
        await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        try {
            // Lock per service/date/class. This is safe across ALL web servers using the same SQL database,
            // but becomes a hotspot for a very popular train: see SCALE.md for partitioned inventory design.
            var resource=$"rail:{req.ServiceId}:{req.TravelDate:yyyyMMdd}:{req.TravelClass}";
            await using(var lockCmd=cn.Command("DECLARE @res int; EXEC @res=sys.sp_getapplock @Resource=@r,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=8000; SELECT @res;",tx).P("@r",resource))
            {
                var code=Convert.ToInt32(await lockCmd.ExecuteScalarAsync(ct));
                if(code<0) throw new BookingException("BUSY","Booking inventory is busy; retry with the same request key.",503);
            }
            // Idempotent even if a client retries after a timeout.
            await using(var prior=cn.Command("SELECT Id FROM dbo.Bookings WITH(UPDLOCK,HOLDLOCK) WHERE UserId=@u AND IdempotencyKey=@k",tx).P("@u",userId).P("@k",req.IdempotencyKey))
            {
                var existing=await prior.ExecuteScalarAsync(ct);
                if(existing is Guid existingId) { await tx.CommitAsync(ct); return await GetOne(userId,existingId,ct); }
            }
            decimal fare;
            await using(var fareCmd=cn.Command("""
                SELECT sc.FarePerSegment * (@to-@from) FROM dbo.ServiceClasses sc
                WHERE sc.ServiceId=@s AND sc.ClassCode=@c
                AND EXISTS(SELECT 1 FROM dbo.ServiceStops WHERE ServiceId=@s AND StopOrder=@from)
                AND EXISTS(SELECT 1 FROM dbo.ServiceStops WHERE ServiceId=@s AND StopOrder=@to)
                """,tx).P("@s",req.ServiceId).P("@c",req.TravelClass).P("@from",req.FromStop).P("@to",req.ToStop))
            {
                var value=await fareCmd.ExecuteScalarAsync(ct);
                if(value is null || value==DBNull.Value) throw new BookingException("INVALID_ROUTE","This train/class/route is unavailable.",400);
                fare=(decimal)value;
            }
            var seatIds=new List<int>();
            await using(var seatCmd=cn.Command("""
                SELECT TOP (@count) s.Id FROM dbo.Seats s
                WHERE s.ServiceId=@s AND s.ClassCode=@c
                AND NOT EXISTS (
                    SELECT 1 FROM dbo.SeatClaims x WITH(UPDLOCK,HOLDLOCK)
                    WHERE x.SeatId=s.Id AND x.ServiceId=@s AND x.TravelDate=@d
                    AND x.SegmentStart<@to AND x.SegmentEnd>@from
                    AND (x.Status='Confirmed' OR (x.Status='Held' AND x.ExpiresUtc>SYSUTCDATETIME()))
                ) ORDER BY s.Id
                """,tx).P("@count",req.Passengers.Count).P("@s",req.ServiceId)
                 .P("@c",req.TravelClass).P("@d",req.TravelDate.ToDateTime(TimeOnly.MinValue))
                 .P("@from",req.FromStop).P("@to",req.ToStop))
            {
                await using var reader=await seatCmd.ExecuteReaderAsync(ct);
                while(await reader.ReadAsync(ct))seatIds.Add(reader.GetInt32(0));
            }
            if(seatIds.Count<req.Passengers.Count)throw new BookingException("SOLD_OUT","Insufficient seats available for this journey.",409);
            var bookingId=Guid.NewGuid();var refNumber="RF"+Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
            await using(var cmd=cn.Command("""
              INSERT dbo.Bookings(Id,UserId,IdempotencyKey,Reference,ServiceId,TravelDate,FromStop,ToStop,ClassCode,Status,Total,HoldExpiresUtc)
              VALUES(@id,@u,@key,@ref,@s,@date,@from,@to,@class,'Held',@total,DATEADD(SECOND,@secs,SYSUTCDATETIME()))
              """,tx).P("@id",bookingId).P("@u",userId).P("@key",req.IdempotencyKey).P("@ref",refNumber)
              .P("@s",req.ServiceId).P("@date",req.TravelDate.ToDateTime(TimeOnly.MinValue))
              .P("@from",req.FromStop).P("@to",req.ToStop).P("@class",req.TravelClass)
              .P("@total",fare*req.Passengers.Count).P("@secs",HoldSeconds))await cmd.ExecuteNonQueryAsync(ct);
            for(int i=0;i<seatIds.Count;i++)
            {
                var p=req.Passengers[i];var seat=seatIds[i];
                await using(var cmd=cn.Command("INSERT dbo.Passengers(BookingId,SeatId,FullName,Age,Gender) VALUES(@b,@s,@n,@a,@g)",tx)
                    .P("@b",bookingId).P("@s",seat).P("@n",p.FullName.Trim()).P("@a",p.Age).P("@g",p.Gender))await cmd.ExecuteNonQueryAsync(ct);
                await using(var cmd=cn.Command("""
                  INSERT dbo.SeatClaims(BookingId,SeatId,ServiceId,TravelDate,SegmentStart,SegmentEnd,Status,ExpiresUtc)
                  VALUES(@b,@seat,@s,@d,@from,@to,'Held',DATEADD(SECOND,@sec,SYSUTCDATETIME()))
                  """,tx).P("@b",bookingId).P("@seat",seat).P("@s",req.ServiceId)
                  .P("@d",req.TravelDate.ToDateTime(TimeOnly.MinValue)).P("@from",req.FromStop)
                  .P("@to",req.ToStop).P("@sec",HoldSeconds))await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return await GetOne(userId,bookingId,ct);
        } catch { try { await tx.RollbackAsync(CancellationToken.None); }catch {} throw; }
    }
    public async Task<BookingSummary> Pay(Guid userId,Guid bookingId,bool success,CancellationToken ct)
    {
        await using var cn=await db.OpenAsync(ct);
        await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        try {
            // Serialize confirmation with fresh holds on the same inventory partition.
            // Without this lock, a hold could expire while a confirmation transaction
            // is still in flight, allowing a second customer to claim the same seat.
            string resource;
            await using(var meta=cn.Command("SELECT ServiceId,TravelDate,ClassCode FROM dbo.Bookings WHERE Id=@b AND UserId=@u",tx).P("@b",bookingId).P("@u",userId))
            await using(var rd=await meta.ExecuteReaderAsync(ct))
            {
                if(!await rd.ReadAsync(ct))throw new BookingException("NOT_FOUND","Booking not found.",404);
                resource=$"rail:{rd.GetInt32(0)}:{rd.GetDateTime(1):yyyyMMdd}:{rd.GetString(2)}";
            }
            await using(var appLock=cn.Command("DECLARE @res int; EXEC @res=sys.sp_getapplock @Resource=@r,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=8000; SELECT @res;",tx).P("@r",resource))
            {
                if(Convert.ToInt32(await appLock.ExecuteScalarAsync(ct))<0)
                    throw new BookingException("BUSY","Inventory is busy. Retry the same payment request.",503);
            }
            Guid actualUser;string status; DateTime? expiry; decimal amount;
            await using(var cmd=cn.Command("SELECT UserId,Status,HoldExpiresUtc,Total FROM dbo.Bookings WITH(UPDLOCK,HOLDLOCK) WHERE Id=@b",tx).P("@b",bookingId))
            await using(var rd=await cmd.ExecuteReaderAsync(ct))
            {
                if(!await rd.ReadAsync(ct))throw new BookingException("NOT_FOUND","Booking not found.",404);
                actualUser=rd.GetGuid(0);status=rd.GetString(1);expiry=rd.IsDBNull(2)?null:rd.GetDateTime(2);amount=rd.GetDecimal(3);
            }
            if(actualUser!=userId)throw new BookingException("NOT_FOUND","Booking not found.",404);
            if(status=="Confirmed") { await tx.CommitAsync(ct);return await GetOne(userId,bookingId,ct); }
            if(status!="Held" || expiry<=DateTime.UtcNow)throw new BookingException("HOLD_EXPIRED","Hold expired. Search and book again.",409);
            if(!success)throw new BookingException("PAYMENT_DECLINED","Simulated payment was declined; hold remains active.",402);
            // DEMO ONLY: must be replaced with VERIFIED provider webhook and idempotent payment reconciliation.
            await using(var payment=cn.Command("INSERT dbo.Payments(Id,BookingId,Provider,ProviderPaymentId,Status,Amount) VALUES(@id,@b,'SIMULATED',@p,'Paid',@a)",tx)
              .P("@id",Guid.NewGuid()).P("@b",bookingId).P("@p",Guid.NewGuid().ToString("N")).P("@a",amount))await payment.ExecuteNonQueryAsync(ct);
            await using(var booking=cn.Command("UPDATE dbo.Bookings SET Status='Confirmed',ConfirmedUtc=SYSUTCDATETIME() WHERE Id=@b AND Status='Held'",tx).P("@b",bookingId))await booking.ExecuteNonQueryAsync(ct);
            await using(var claim=cn.Command("UPDATE dbo.SeatClaims SET Status='Confirmed',ExpiresUtc=NULL WHERE BookingId=@b AND Status='Held'",tx).P("@b",bookingId))await claim.ExecuteNonQueryAsync(ct);
            await using(var evt=cn.Command("INSERT dbo.Outbox(BookingId,EventType,Payload) VALUES(@b,'BookingConfirmed',@payload)",tx)
                .P("@b",bookingId).P("@payload",$"{{\"bookingId\":\"{bookingId}\"}}"))await evt.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return await GetOne(userId,bookingId,ct);
        } catch {try {await tx.RollbackAsync(CancellationToken.None);} catch{} throw;}
    }
    public async Task<BookingSummary> GetOne(Guid userId, Guid id,CancellationToken ct)
    {
        await using var cn=await db.OpenAsync(ct);
        await using var cmd=cn.Command("""
          SELECT b.Id,b.Reference,b.Status,b.Total,b.HoldExpiresUtc,s.Name,s.Number,fr.Name,too.Name,b.TravelDate
          FROM dbo.Bookings b JOIN dbo.Services s ON s.Id=b.ServiceId
          JOIN dbo.ServiceStops fs ON fs.ServiceId=b.ServiceId AND fs.StopOrder=b.FromStop
          JOIN dbo.ServiceStops ts ON ts.ServiceId=b.ServiceId AND ts.StopOrder=b.ToStop
          JOIN dbo.Stations fr ON fr.Id=fs.StationId JOIN dbo.Stations too ON too.Id=ts.StationId
          WHERE b.UserId=@u AND b.Id=@b
          """).P("@u",userId).P("@b",id);
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        if(!await rd.ReadAsync(ct))throw new BookingException("NOT_FOUND","Booking not found.",404);
        var status=rd.GetString(2);
        var expiry=rd.IsDBNull(4)?(DateTime?)null:rd.GetDateTime(4);
        if(status=="Held" && expiry<=DateTime.UtcNow)status="Expired";
        return new BookingSummary(rd.GetGuid(0),rd.GetString(1),status,rd.GetDecimal(3),expiry,
            rd.GetString(5),rd.GetString(6),rd.GetString(7),rd.GetString(8),DateOnly.FromDateTime(rd.GetDateTime(9)));
    }
    public async Task<object> MyBookings(Guid userId,CancellationToken ct)
    {
        var ids=new List<Guid>();
        await using(var cn=await db.OpenAsync(ct))
        await using(var cmd=cn.Command("SELECT TOP (30) Id FROM dbo.Bookings WHERE UserId=@u ORDER BY CreatedUtc DESC").P("@u",userId))
        await using(var rd=await cmd.ExecuteReaderAsync(ct))while(await rd.ReadAsync(ct))ids.Add(rd.GetGuid(0));
        var items=new List<BookingSummary>();
        foreach(var id in ids)items.Add(await GetOne(userId,id,ct));
        return items;
    }
    public async Task<int> ExpireHolds(CancellationToken ct)
    {
        await using var cn=await db.OpenAsync(ct);
        await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(ct);
        try {
            await using var cmd=cn.Command("""
             UPDATE dbo.Bookings SET Status='Expired' WHERE Status='Held' AND HoldExpiresUtc<=SYSUTCDATETIME();
             DECLARE @count int=@@ROWCOUNT;
             UPDATE c SET Status='Expired' FROM dbo.SeatClaims c
             WHERE c.Status='Held' AND EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.Id=c.BookingId AND b.Status='Expired');
             SELECT @count;
             """,tx);
            var count=Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
            await tx.CommitAsync(ct);return count;
        }catch {await tx.RollbackAsync(CancellationToken.None);throw;}
    }
}
