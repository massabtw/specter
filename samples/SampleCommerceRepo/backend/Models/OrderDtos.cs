namespace SampleCommerce.Models;

public sealed class OrderSummaryDto
{
    public long Id { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string StatusCode { get; set; } = string.Empty;
    public long TotalCents { get; set; }
    public string? CouponCode { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class OrderDetailDto
{
    public long Id { get; init; }
    public string OrderNumber { get; init; } = string.Empty;
    public long CustomerId { get; init; }
    public string CustomerName { get; init; } = string.Empty;
    public string CustomerEmail { get; init; } = string.Empty;
    public string StatusCode { get; init; } = string.Empty;
    public long TotalCents { get; init; }
    public required string Currency { get; init; }
    public string? CouponCode { get; init; }
    public bool IsExpedited { get; init; }
    public DateTime CreatedAt { get; init; }
    public List<OrderItemDto> Items { get; set; } = new();
}

public sealed class OrderItemDto
{
    public long Id { get; set; }
    public long OrderId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public long UnitPriceCents { get; set; }
}

public sealed record CreateOrderRequest(
    string OrderNumber,
    long CustomerId,
    long TotalCents,
    string Currency,
    string? CouponCode,
    bool IsExpedited);

public sealed record OrderCreatedResponse(
    string OrderNumber,
    int RowsAffected);

public sealed record UpdateOrderStatusRequest(
    string StatusCode,
    string Reason);
