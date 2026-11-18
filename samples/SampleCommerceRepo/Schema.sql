CREATE TABLE orders (
    id INT PRIMARY KEY,
    customer_id INT NOT NULL,
    total_cents BIGINT NOT NULL,
    coupon_code VARCHAR(32) NULL,
    status_code VARCHAR(20) NOT NULL,
    created_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX idx_orders_customer ON orders(customer_id);
