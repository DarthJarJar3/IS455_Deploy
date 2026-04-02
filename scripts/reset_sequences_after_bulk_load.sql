-- Run in Supabase SQL Editor after importing rows from SQLite with explicit IDs.
-- Ensures the next auto-generated keys do not collide with migrated data.

SELECT setval(
  pg_get_serial_sequence('customers', 'customer_id'),
  COALESCE((SELECT MAX(customer_id) FROM customers), 1),
  true
);

SELECT setval(
  pg_get_serial_sequence('products', 'product_id'),
  COALESCE((SELECT MAX(product_id) FROM products), 1),
  true
);

SELECT setval(
  pg_get_serial_sequence('orders', 'order_id'),
  COALESCE((SELECT MAX(order_id) FROM orders), 1),
  true
);

SELECT setval(
  pg_get_serial_sequence('order_items', 'order_item_id'),
  COALESCE((SELECT MAX(order_item_id) FROM order_items), 1),
  true
);
