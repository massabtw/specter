export interface OrderSummary {
  id: number;
  totalCents: number;
  couponCode: string;
  legacyDiscount: string;
}

export async function fetchOrderSummary(id: number): Promise<OrderSummary> {
  const response = await fetch(`/api/orders/${id}`);
  if (!response.ok) {
    throw new Error(`HTTP ${response.status}`);
  }
  return (await response.json()) as OrderSummary;
}
