using System.Data;
using Dapper;
using SampleCommerce.Models;

namespace SampleCommerce.Repositories;

public sealed class OrderRepository
{
    private readonly IDbConnection _connection;

    private const string SelectOrdersByStatusSql = """
        SELECT
            o.id AS Id,
            o.order_number AS OrderNumber,
            c.full_name AS CustomerName,
            o.status_code AS StatusCode,
            o.total_cents AS TotalCent,
            o.coupon_code AS CouponCode,
            o.created_at AS CreatedAt
        FROM orders o
        INNER JOIN customers c ON c.id = o.customer_id
        WHERE o.status_code = @Status
        ORDER BY o.created_at DESC
        LIMIT @Limit
        """;

    private const string SelectOrderItemsSql = """
        SELECT
            oi.id AS Id,
            oi.order_id AS OrderId,
            oi.sku AS Sku,
            oi.product_name AS ProductName,
            oi.quantity AS Quantity,
            oi.unit_price_cents AS UnitPriceCents
        FROM order_items oi
        WHERE oi.order_id = @OrderId
        ORDER BY oi.id ASC
        """;

    private const string InsertOrderSql = """
        INSERT INTO orders (
            order_number,
            customer_id,
            status_code,
            total_cents,
            currency,
            coupon_code,
            is_expedited,
            created_at
        )
        VALUES (
            @OrderNumber,
            @CustomerId,
            @StatusCode,
            @TotalCents,
            @Currency,
            @CouponCode,
            @IsExpedited,
            @CreatedAt
        )
        """;

    public OrderRepository(IDbConnection connection)
    {
        _connection = connection;
    }

    public async Task<IReadOnlyList<OrderSummaryDto>> GetOrdersByStatusAsync(string status, int limit = 50)
    {
        var rows = await _connection.QueryAsync<OrderSummaryDto>(
            SelectOrdersByStatusSql,
            new
            {
                Status = status,
                Limit = limit
            });

        return rows.AsList();
    }

    public async Task<OrderDetailDto?> GetOrderDetailByIdAsync(long orderId)
    {
        const string detailSql =
            "SELECT o.id, o.order_number, o.customer_id, c.full_name AS CustomerName, " +
            "c.email AS CustomerEmail, o.status_code, o.total_cents, " +
            "o.coupon_code, o.is_expedited, o.created_at " +
            "FROM orders o " +
            "INNER JOIN customers c ON c.id = o.customer_id " +
            "WHERE o.id = @OrderId";

        var order = await _connection.QueryFirstOrDefaultAsync<OrderDetailDto>(
            detailSql,
            new { OrderId = orderId });

        if (order is null)
        {
            return null;
        }

        var items = await _connection.QueryAsync<OrderItemDto>(
            SelectOrderItemsSql,
            new { OrderId = order.Id });

        order.Items = items.AsList();
        return order;
    }

    public async Task<IReadOnlyList<OrderDetailDto>> GetOrdersWithItemsByCustomerAsync(long customerId)
    {
        const string customerOrdersSql = """
            SELECT
                o.id AS Id,
                o.order_number AS OrderNumber,
                o.customer_id AS CustomerId,
                c.full_name AS CustomerName,
                c.email AS CustomerEmail,
                o.status_code AS StatusCode,
                o.total_cents AS TotalCents,
                o.currency AS Currency,
                o.coupon_code AS CouponCode,
                o.is_expedited AS IsExpedited,
                o.created_at AS CreatedAt
            FROM orders o
            INNER JOIN customers c ON c.id = o.customer_id
            WHERE o.customer_id = @CustomerId
            ORDER BY o.created_at DESC
            """;

        var orders = (await _connection.QueryAsync<OrderDetailDto>(
            customerOrdersSql,
            new { CustomerId = customerId })).AsList();

        foreach (var order in orders)
        {
            var items = await _connection.QueryAsync<OrderItemDto>(
                SelectOrderItemsSql,
                new { OrderId = order.Id });

            order.Items = items.AsList();
        }

        return orders;
    }

    public async Task<int> CreateOrderAsync(CreateOrderRequest request)
    {
        return await _connection.ExecuteAsync(
            InsertOrderSql,
            new
            {
                request.OrderNumber,
                StatusCode = "PENDING",
                request.TotalCents,
                request.Currency,
                request.CouponCode,
                IsExpedited = request.IsExpedited ? 1 : 0,
                CreatedAt = DateTime.UtcNow.ToString("O")
            });
    }

    public async Task<int> UpdateOrderStatusAsync(long orderId, string statusCode, string reason)
    {
        const string updateSql = """
            UPDATE orders
            SET status_code = @StatusCode
            WHERE id = @OrderId
            """;

        return await _connection.ExecuteAsync(
            updateSql,
            new
            {
                OrderId = orderId,
                StatusCode = statusCode,
                AuditReason = reason
            });
    }
}
