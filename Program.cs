using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.SignalR;
using RailFlow.Live.Services;
using RailFlow.Live.Models;

var builder=WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<SqlDb>();
builder.Services.AddScoped<RailRepository>();
builder.Services.AddHostedService<MaintenanceWorker>();
builder.Services.AddAntiforgery(o=>o.HeaderName="RequestVerificationToken");
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
 .AddCookie(o=>{o.Cookie.Name=builder.Environment.IsDevelopment()?"RailFlow.Dev":"__Host-RailFlow";o.Cookie.HttpOnly=true;o.Cookie.SameSite=SameSiteMode.Strict;
   o.Cookie.SecurePolicy=builder.Environment.IsDevelopment()?CookieSecurePolicy.SameAsRequest:CookieSecurePolicy.Always; o.LoginPath="/";o.Events.OnRedirectToLogin=c=>{c.Response.StatusCode=401;return Task.CompletedTask;};
   o.Events.OnRedirectToAccessDenied=c=>{c.Response.StatusCode=403;return Task.CompletedTask;};});
builder.Services.AddAuthorization();
var signalr=builder.Services.AddSignalR();
if(builder.Configuration.GetValue<bool>("Redis:Enabled"))
{
    var connection=builder.Configuration["Redis:Connection"] ?? throw new InvalidOperationException("Redis connection missing");
    builder.Services.AddStackExchangeRedisCache(o=>{o.Configuration=connection;o.InstanceName="RailFlow:";});
    signalr.AddStackExchangeRedis(connection);
}
else builder.Services.AddDistributedMemoryCache(); // single-instance ONLY
builder.Services.AddRateLimiter(o=>{
  o.RejectionStatusCode=429;
  o.AddPolicy("booking",ctx=>RateLimitPartition.GetFixedWindowLimiter(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
      _=>new FixedWindowRateLimiterOptions{PermitLimit=12,Window=TimeSpan.FromMinutes(1),QueueLimit=0,AutoReplenishment=true}));
  o.AddPolicy("auth",ctx=>RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
      _=>new FixedWindowRateLimiterOptions{PermitLimit=10,Window=TimeSpan.FromMinutes(1),QueueLimit=0,AutoReplenishment=true}));
});
var app=builder.Build();
app.UseHttpsRedirection();
app.UseDefaultFiles();app.UseStaticFiles();
app.UseAuthentication();app.UseAuthorization();app.UseRateLimiter();
app.Use(async(ctx,next)=>{
 try {await next();}
 catch(BookingException ex)when(!ctx.Response.HasStarted){
  ctx.Response.StatusCode=ex.Status;await ctx.Response.WriteAsJsonAsync(new ApiError(ex.Code,ex.Message));
 }
 catch(Microsoft.Data.SqlClient.SqlException ex)when(!ctx.Response.HasStarted){
  app.Logger.LogError(ex,"Database operation failed");ctx.Response.StatusCode=503;
  await ctx.Response.WriteAsJsonAsync(new ApiError("DATABASE_UNAVAILABLE","Database temporarily unavailable."));
 }
});
app.MapGet("/health/live",()=>Results.Ok(new {status="live"}));
app.MapGet("/health/ready",async(SqlDb db,CancellationToken ct)=>{
 try { await using var cn=await db.OpenAsync(ct); return Results.Ok(new {status="ready"}); }
 catch{return Results.StatusCode(503);}
});
app.MapGet("/api/csrf",(IAntiforgery anti,HttpContext ctx)=>{
 var tokens=anti.GetAndStoreTokens(ctx); return Results.Ok(new {token=tokens.RequestToken});
});
// CSRF validation on all state-mutating JSON endpoints. SameSite Strict plus antiforgery token.
var api=app.MapGroup("/api");
api.AddEndpointFilter(async(context,next)=>{
 if(context.HttpContext.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE")
 {
  var anti=context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>();
  if(!await anti.IsRequestValidAsync(context.HttpContext))return Results.Json(new ApiError("CSRF","Refresh page and retry."),statusCode:400);
 }
 return await next(context);
});
static Guid UserId(ClaimsPrincipal user)=>Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
static async Task Signin(HttpContext ctx,Guid id,string email,string name){
 var identity=new ClaimsIdentity(new[]{new Claim(ClaimTypes.NameIdentifier,id.ToString()),new Claim(ClaimTypes.Email,email),new Claim(ClaimTypes.Name,name)},CookieAuthenticationDefaults.AuthenticationScheme);
 await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,new ClaimsPrincipal(identity));
}
api.MapPost("/register",async(RegisterRequest request,RailRepository repo,HttpContext ctx,CancellationToken ct)=>{
 var user=await repo.Register(request,ct);await Signin(ctx,user!.Value.Id,user.Value.Email,user.Value.Name);return Results.Ok(new {name=user.Value.Name,email=user.Value.Email});
}).RequireRateLimiting("auth");
api.MapPost("/login",async(LoginRequest request,RailRepository repo,HttpContext ctx,CancellationToken ct)=>{
 var user=await repo.Login(request,ct);
 if(user is null)return Results.Json(new ApiError("INVALID_CREDENTIALS","Invalid email or password."),statusCode:401);
 await Signin(ctx,user.Value.Id,user.Value.Email,user.Value.Name);return Results.Ok(new {name=user.Value.Name,email=user.Value.Email});
}).RequireRateLimiting("auth");
api.MapPost("/logout",async(HttpContext ctx)=>{await ctx.SignOutAsync();return Results.Ok(new {ok=true});}).RequireAuthorization();
api.MapGet("/me",(ClaimsPrincipal principal)=>principal.Identity?.IsAuthenticated==true
 ?Results.Ok(new {name=principal.Identity.Name,email=principal.FindFirstValue(ClaimTypes.Email)})
 :Results.Unauthorized());
api.MapGet("/stations",async(RailRepository repo,CancellationToken ct)=>Results.Ok(await repo.Stations(ct)));
api.MapGet("/search",async(int from,int to,DateOnly date,RailRepository repo,CancellationToken ct)=>Results.Ok(await repo.Search(from,to,date,ct)));
api.MapPost("/bookings/hold",async(BookingRequest request,ClaimsPrincipal user,RailRepository repo,IHubContext<RailHub> hub,CancellationToken ct)=>{
 var b=await repo.Hold(UserId(user),request,ct);
 await hub.Clients.Group($"train:{request.ServiceId}:{request.TravelDate:yyyy-MM-dd}").SendAsync("inventoryChanged",new{serviceId=request.ServiceId,date=request.TravelDate},ct);
 return Results.Ok(b);
}).RequireAuthorization().RequireRateLimiting("booking");
api.MapPost("/bookings/{id:guid}/pay-demo",async(Guid id,PayRequest request,ClaimsPrincipal user,RailRepository repo,CancellationToken ct)=>{
 return Results.Ok(await repo.Pay(UserId(user),id,request.SimulateSuccess,ct));
}).RequireAuthorization().RequireRateLimiting("booking");
api.MapGet("/bookings",async(ClaimsPrincipal user,RailRepository repo,CancellationToken ct)=>Results.Ok(await repo.MyBookings(UserId(user),ct))).RequireAuthorization();
api.MapGet("/bookings/{id:guid}",async(Guid id,ClaimsPrincipal user,RailRepository repo,CancellationToken ct)=>Results.Ok(await repo.GetOne(UserId(user),id,ct))).RequireAuthorization();
app.MapHub<RailHub>("/hubs/rail");
app.Run();
