using System.Data;
using Dapper;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using SampleCommerce.Models;
using SampleCommerce.Repositories;

DefaultTypeMap.MatchNamesWithUnderscores = true;

var builder = WebApplication.CreateBuilder(args);

var dbPath = Path.Combine(builder.Environment.ContentRootPath, "sample_commerce.db");
var connectionString = builder.Configuration.GetConnectionString("CommerceDb")
    ?? $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared";

builder.Services.AddScoped<IDbConnection>(_ =>
{
    var connection = new SqliteConnection(connectionString);
    connection.Open();
    return connection;
});
builder.Services.AddScoped<OrderRepository>();

var app = builder.Build();

EnsureSchemaInitialized(connectionString, builder.Environment.ContentRootPath);

app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    service = "SampleCommerce",
    timestamp = DateTime.UtcNow
}));

var ordersGroup = app.MapGroup("/api/orders");

ordersGroup.MapGet("/", async Task<IReadOnlyList<OrderSummaryDto>> (
    string? status,
    int? limit,
    OrderRepository repository) =>
{
    return await repository.GetOrdersByStatusAsync(status ?? "PENDING", limit ?? 50);
});

ordersGroup.MapGet("/{id}", async Task<Results<Ok<OrderDetailDto>, NotFound>> (
    long id,
    OrderRepository repository) =>
{
    var order = await repository.GetOrderDetailByIdAsync(id);
    return order is null ? TypedResults.NotFound() : TypedResults.Ok(order);
});

ordersGroup.MapGet("/customer/{customerId}", async Task<Ok<IReadOnlyList<OrderDetailDto>>> (
    long customerId,
    OrderRepository repository) =>
{
    var orders = await repository.GetOrdersWithItemsByCustomerAsync(customerId);
    return TypedResults.Ok(orders);
});

ordersGroup.MapPost("/", async Task<Results<Created<OrderCreatedResponse>, BadRequest<string>>> (
    CreateOrderRequest request,
    OrderRepository repository) =>
{
    if (string.IsNullOrWhiteSpace(request.OrderNumber) || request.TotalCents < 0)
    {
        return TypedResults.BadRequest("OrderNumber is required and TotalCents must be non-negative.");
    }

    var rowsAffected = await repository.CreateOrderAsync(request);
    return TypedResults.Created(
        $"/api/orders?status=PENDING",
        new OrderCreatedResponse(request.OrderNumber, rowsAffected));
});

ordersGroup.MapPut("/{id}/status", async Task<Results<NoContent, NotFound>> (
    long id,
    UpdateOrderStatusRequest request,
    OrderRepository repository) =>
{
    var affected = await repository.UpdateOrderStatusAsync(id, request.StatusCode, request.Reason);
    return affected == 0 ? TypedResults.NotFound() : TypedResults.NoContent();
});

app.Run();

static void EnsureSchemaInitialized(string connectionString, string contentRoot)
{
    using var connection = new SqliteConnection(connectionString);
    connection.Open();

    using var checkCmd = connection.CreateCommand();
    checkCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'orders';";
    var exists = Convert.ToInt64(checkCmd.ExecuteScalar()) > 0;
    if (exists)
    {
        return;
    }

    var schemaPath = Path.Combine(contentRoot, "Schema.sql");
    if (!File.Exists(schemaPath))
    {
        schemaPath = Path.Combine(AppContext.BaseDirectory, "Schema.sql");
    }

    if (!File.Exists(schemaPath))
    {
        return;
    }

    using var schemaCmd = connection.CreateCommand();
    schemaCmd.CommandText = File.ReadAllText(schemaPath);
    schemaCmd.ExecuteNonQuery();

    using var seedCmd = connection.CreateCommand();
    seedCmd.CommandText = """
        INSERT INTO customers (email, full_name, tier, created_at)
        VALUES
            ('alice@northwind.dev', 'Alice Mercer', 'enterprise', '2026-11-01T10:00:00Z'),
            ('bruno@apexretail.io', 'Bruno Oliveira', 'standard', '2026-11-05T14:30:00Z');

        INSERT INTO orders (order_number, customer_id, status_code, total_cents, currency, coupon_code, is_expedited, created_at)
        VALUES
            ('ORD-2026-1001', 1, 'PENDING', 14900, 'USD', 'BLACKFRIDAY20', 1, '2026-11-10T09:15:00Z'),
            ('ORD-2026-1002', 2, 'PAID', 5400, 'USD', NULL, 0, '2026-11-11T16:45:00Z');

        INSERT INTO order_items (order_id, sku, product_name, quantity, unit_price_cents)
        VALUES
            (1, 'SKU-MECH-KB', 'Tactile Mechanical Keyboard', 1, 12900),
            (1, 'SKU-USB-C', 'Braided USB-C Cable', 1, 2000),
            (2, 'SKU-PAD-XL', 'Desk Mat XL', 2, 2700);
        """;
    seedCmd.ExecuteNonQuery();
}
