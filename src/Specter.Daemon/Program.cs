var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    service = "specter-daemon",
    version = "1.0.0",
    timestampUtc = DateTimeOffset.UtcNow
}));

app.Run();

public partial class Program
{
}
