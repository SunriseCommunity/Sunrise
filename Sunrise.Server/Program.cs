using DotNetEnv;
using Hangfire;
using Sunrise.Processing;
using Sunrise.Server;
using Sunrise.Server.Middlewares;
using Sunrise.Shared.Application;
using Sunrise.Shared.Database;
using Sunrise.Shared.Repositories;

var builder = WebApplication.CreateBuilder(args);

Env.TraversePath().Load(Bootstrap.GetEnvFilename());

builder.Services.AddHealthChecks();

builder.AddServices();
builder.AddDatabaseServices();

builder.AddSingletons();

builder.AddMiddlewares();
builder.AddApiEndpoints();
builder.AddApiDocs();
builder.AddProblemDetails();

builder.AddAuthorizationPolicies();

builder.AddSunriseDbContextPool();

builder.AddHangfire();
builder.AddTelemetry();
builder.AddCustomLogging();

builder.Configure();

var app = builder.Build();

var recurringJobManager = app.Services.GetRequiredService<IRecurringJobManager>();

// TODO: Authorisation doesn't work correctly, for security reasons I'm going to disable it completely for now. Thanks to vertexxdev for reporting this.
// app.UseHangfireDashboard("/hangfire",
//     new DashboardOptions
//     {
//         Authorization = [new HangfireAuthorizationFilter()]
//     });

app.Setup();
app.UseHealthChecks("/health");
app.UseScalarApiReference();

await app.ApplyDatabaseBootstrapping();
app.UseStaticBackgrounds();

app.UseExceptionHandler();
app.UseStatusCodePages();

app.UseWebSockets();
app.Configure();

app.WarmUpSingletons();
RecurringJobs.Initialize(recurringJobManager);
ProcessingJobs.Initialize(recurringJobManager);

if (Configuration.ClearCacheOnStartup)
{
    using var scope = app.Services.CreateScope();
    var database = scope.ServiceProvider.GetRequiredService<DatabaseService>();
    await database.FlushAndUpdateRedisCache(false);
}

var sessions = app.Services.GetRequiredService<SessionRepository>();
await sessions.AddBotToSession();
await RecurringJobs.RefreshServerBotAccount(CancellationToken.None);

await app.RunAsync();

namespace Sunrise.Server
{
    public class Program;
}