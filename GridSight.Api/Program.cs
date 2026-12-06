using System.Security.Cryptography;
using System.Text;
using GridSight.Api;

var apiKey = Environment.GetEnvironmentVariable("GRIDSIGHT_API_KEY");
if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length < 32)
    throw new InvalidOperationException("Set GRIDSIGHT_API_KEY to a random secret containing at least 32 characters before starting GridSight.Api.");

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(
    Environment.GetEnvironmentVariable("GRIDSIGHT_API_URL")
    ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
    ?? "http://127.0.0.1:5080");
builder.Services.AddProblemDetails();
builder.Services.AddSingleton<GridSightApiRuntime>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<GridSightApiRuntime>());

var app = builder.Build();
app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/v1"))
    {
        var suppliedKey = context.Request.Headers["X-GridSight-Api-Key"].ToString();
        var suppliedBytes = Encoding.UTF8.GetBytes(suppliedKey);
        var expectedBytes = Encoding.UTF8.GetBytes(apiKey);
        if (suppliedBytes.Length != expectedBytes.Length
            || !CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "A valid X-GridSight-Api-Key header is required." });
            return;
        }
    }
    await next();
});

app.MapGridSightApi();
app.Run();

public partial class Program { }
