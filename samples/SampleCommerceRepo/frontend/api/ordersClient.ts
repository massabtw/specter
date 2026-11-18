export interface OrderItem {
  id: number;
  orderId: number;
  sku: string;
  productName: string;
  quantity: number;
  unitPriceCents: number;
}

export interface OrderSummary {
  id: number;
  orderNumber: string;
  customerName: string;
  statusCode: string;
  totalCents: number;
  couponCode: string;
  createdAt: string;
  legacyChannelCode: string;
}

export interface OrderDetail {
  id: number;
  orderNumber: string;
  customerId: number;
  customerName: string;
  customerEmail: string;
  statusCode: string;
  totalCents: number;
  currency: string;
  couponCode: string | null;
  isExpedited: number;
  createdAt: string;
  items: OrderItem[];
}

export interface CreateOrderPayload {
  orderNumber: string;
  customerId: number;
  totalCents: number;
  currency: string;
  couponCode?: string | null;
  isExpedited: boolean;
}

export interface OrderCreatedResponse {
  orderNumber: string;
  rowsAffected: number;
}

export async function fetchOrders(status = "PENDING"): Promise<OrderSummary[]> {
  const response = await fetch(`/api/orders?status=${encodeURIComponent(status)}`);
  if (!response.ok) {
    throw new Error(`Failed to fetch orders (${response.status})`);
  }
  return (await response.json()) as OrderSummary[];
}

export async function fetchOrderById(id: number): Promise<OrderDetail> {
  const response = await fetch(`/api/orders/${id}`);
  if (!response.ok) {
    throw new Error(`Failed to load order #${id} (${response.status})`);
  }
  return (await response.json()) as OrderDetail;
}

export async function fetchCustomerOrders(customerId: number): Promise<OrderDetail[]> {
  const response = await fetch(`/api/orders/customer/${customerId}`);
  if (!response.ok) {
    throw new Error(`Failed to load orders for customer #${customerId} (${response.status})`);
  }
  return (await response.json()) as OrderDetail[];
}

export async function createOrder(payload: CreateOrderPayload): Promise<OrderCreatedResponse> {
  const response = await fetch("/api/orders", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
  });
  if (!response.ok) {
    throw new Error(`Failed to create order (${response.status})`);
  }
  return (await response.json()) as OrderCreatedResponse;
}
