using System.Data;
using Dapper;

namespace SampleCommerceRepo;

public class OrderRepository
{
    private readonly IDbConnection _conn;

    public OrderRepository(IDbConnection conn)
    {
        _conn = conn;
    }

    public async Task<OrderSummaryDto?> GetOrderSummaryAsync(int id, string status = "PAID")
    {
        const string sql = """
            SELECT id, total_cents AS TotalAmountCents, coupon_code
            FROM orders
            WHERE status_code = @Status
            """;

        return await _conn.QueryFirstOrDefaultAsync<OrderSummaryDto>(
            sql,
            new { Status = status });
    }

    public async Task<int> MarkOrderPaidAsync(int id)
    {
        return await _conn.ExecuteAsync(
            "UPDATE orders SET status_code = @NewStatus WHERE id = @OrderId AND customer_id = @CustomerId",
            new { OrderId = id, NewStatus = "PAID", UnusedFlag = true });
    }

    public async Task<List<OrderSummaryDto>> SyncOrderItemsAsync(IEnumerable<int> orderIds)
    {
        var results = new List<OrderSummaryDto>();
        foreach (var orderId in orderIds)
        {
            var rows = await _conn.QueryAsync<OrderSummaryDto>(
                "SELECT id, total_cents AS TotalCents, coupon_code, 'demo@example.com' AS CustomerEmail FROM orders WHERE id = @OrderId",
                new { OrderId = orderId });
            results.AddRange(rows);
        }

        return results;
    }
}
