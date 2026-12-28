using System.Net;
using MySqlConnector;
using NeonDrift.Api.Configuration;
using NeonDrift.Api.Data;
using NeonDrift.Api.Features.Accounts;
using NeonDrift.Api.Features.Leaderboard;
using NeonDrift.Api.Features.Players;
using NeonDrift.Api.Features.Recharge;
using NeonDrift.Api.Features.Rooms;
using NeonDrift.Api.Features.Social;
using NeonDrift.Api.Http;

var builder = WebApplication.CreateSlimBuilder(args);
var options = ApiOptions.FromEnvironment(builder.Configuration);

builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = ApiOptions.MaxBodyBytes;
    if (IPAddress.TryParse(options.Host, out var address)) kestrel.Listen(address, options.Port);
    else if (options.Host == "localhost") kestrel.ListenLocalhost(options.Port);
    else kestrel.ListenAnyIP(options.Port);
});

builder.Services
    .AddSingleton(options)
    .AddSingleton(_ => new MySqlDataSourceBuilder(options.ConnectionString).Build())
    .AddSingleton<Database>()
    .AddSingleton<SecretHasher>()
    .AddSingleton<LeaderboardService>()
    .AddSingleton<LiveRooms>()
    .AddSingleton<RoomService>()
    .AddSingleton<SocialService>()
    .AddSingleton<MessageService>()
    .AddSingleton<AccountService>()
    .AddSingleton<PlayerIdentityService>()
    .AddSingleton<RechargeService>()
    .AddSingleton<ApiEndpoint>()
    .AddHostedService<ExpiredDataCleaner>();

var app = builder.Build();
var endpoint = app.Services.GetRequiredService<ApiEndpoint>();
app.Run(endpoint.HandleAsync);

app.Logger.LogInformation("neondrift-api 监听 http://{Host}:{Port}", options.Host, options.Port);
app.Run();
