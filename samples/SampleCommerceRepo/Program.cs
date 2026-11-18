using SampleCommerceRepo;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/api/orders/{id}", async Task<OrderSummaryDto?> (int id, OrderRepository repo) =>
    await repo.GetOrderSummaryAsync(id));

app.Run();
