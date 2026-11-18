namespace SampleCommerceRepo;

public class OrderSummaryDto
{
    public int Id { get; set; }
    public long TotalCents { get; set; }
    public string? CouponCode { get; set; }
    public required string CustomerEmail { get; set; }
}
