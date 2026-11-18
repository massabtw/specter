import React, { useEffect, useState } from "react";
import {
  fetchOrderById,
  fetchOrders,
  type OrderDetail,
  type OrderSummary,
} from "../api/ordersClient";

const ORDER_STATUSES = ["PENDING", "PAID", "SHIPPED", "CANCELLED"] as const;

function formatCents(cents: number, currency = "USD"): string {
  return new Intl.NumberFormat("en-US", {
    style: "currency",
    currency,
  }).format(cents / 100);
}

export function OrdersTable(): React.ReactElement {
  const [statusFilter, setStatusFilter] = useState<string>("PENDING");
  const [orders, setOrders] = useState<OrderSummary[]>([]);
  const [selectedOrder, setSelectedOrder] = useState<OrderDetail | null>(null);
  const [loading, setLoading] = useState<boolean>(true);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);

  useEffect(() => {
    let active = true;
    setLoading(true);
    setErrorMessage(null);

    fetchOrders(statusFilter)
      .then((data) => {
        if (active) {
          setOrders(data);
        }
      })
      .catch((err: unknown) => {
        if (active) {
          setErrorMessage(err instanceof Error ? err.message : "Failed to load orders");
        }
      })
      .finally(() => {
        if (active) {
          setLoading(false);
        }
      });

    return () => {
      active = false;
    };
  }, [statusFilter]);

  async function handleInspectOrder(orderId: number): Promise<void> {
    try {
      const detail = await fetchOrderById(orderId);
      setSelectedOrder(detail);
    } catch (err: unknown) {
      setErrorMessage(err instanceof Error ? err.message : "Failed to load order details");
    }
  }

  return (
    <section className="orders-dashboard">
      <header className="orders-header">
        <h2>Commerce Orders</h2>
        <label>
          Status:
          <select
            value={statusFilter}
            onChange={(event) => setStatusFilter(event.target.value)}
          >
            {ORDER_STATUSES.map((status) => (
              <option key={status} value={status}>
                {status}
              </option>
            ))}
          </select>
        </label>
      </header>

      {errorMessage && <p role="alert">{errorMessage}</p>}

      {loading ? (
        <p>Loading orders...</p>
      ) : (
        <table>
          <thead>
            <tr>
              <th>Order</th>
              <th>Customer</th>
              <th>Channel</th>
              <th>Status</th>
              <th>Coupon</th>
              <th>Total</th>
              <th>Created</th>
              <th>Actions</th>
            </tr>
          </thead>
          <tbody>
            {orders.map((order) => (
              <tr key={order.id}>
                <td>{order.orderNumber}</td>
                <td>{order.customerName}</td>
                <td>{order.legacyChannelCode}</td>
                <td>{order.statusCode}</td>
                <td>{order.couponCode.trim().toUpperCase()}</td>
                <td>{formatCents(order.totalCents)}</td>
                <td>{new Date(order.createdAt).toLocaleDateString()}</td>
                <td>
                  <button
                    type="button"
                    onClick={() => void handleInspectOrder(order.id)}
                  >
                    Inspect
                  </button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}

      {selectedOrder && (
        <aside className="order-detail-drawer">
          <h3>
            Order {selectedOrder.orderNumber} ({selectedOrder.currency})
          </h3>
          <p>
            Customer: {selectedOrder.customerName} &lt;{selectedOrder.customerEmail}&gt;
          </p>
          <p>
            Shipping Tier: {selectedOrder.isExpedited === 1 ? "Expedited" : "Standard"}
          </p>
          <p>Coupon: {selectedOrder.couponCode ?? "None"}</p>
          <ul>
            {selectedOrder.items.map((item) => (
              <li key={item.id}>
                {item.sku} — {item.productName} x{item.quantity} (
                {formatCents(item.unitPriceCents, selectedOrder.currency)})
              </li>
            ))}
          </ul>
        </aside>
      )}
    </section>
  );
}
