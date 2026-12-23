-- The database of `meowquery --demo`, made in memory at its first use. Everything in it is made up, and shaped so that it can't
-- belong to anyone: example.com addresses, 555-01xx phone numbers, 000- national ids, card numbers that no bank gives out,
-- 192.0.2.x addresses.
CREATE TABLE departments (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE, budget NUMERIC NOT NULL);
INSERT INTO departments VALUES (1, 'Sales', 250000), (2, 'Support', 120000), (3, 'Warehouse', 180000), (4, 'Finance', 150000), (5, 'IT', 300000);

CREATE TABLE names (n INTEGER PRIMARY KEY, first TEXT NOT NULL, last TEXT NOT NULL);
INSERT INTO names VALUES (0, 'Anna', 'Berg'), (1, 'Minh', 'Tran'), (2, 'Omar', 'Haddad'), (3, 'Lucia', 'Moreno'), (4, 'Peter', 'Novak'), (5, 'Yuki', 'Sato'),
  (6, 'Grace', 'Okafor'), (7, 'Ivan', 'Petrov'), (8, 'Chloe', 'Martin'), (9, 'Linh', 'Pham'), (10, 'David', 'Cohen');

CREATE TABLE employees (id INTEGER PRIMARY KEY, department_id INTEGER NOT NULL REFERENCES departments (id), manager_id INTEGER REFERENCES employees (id),
  first_name TEXT NOT NULL, last_name TEXT NOT NULL, email TEXT NOT NULL UNIQUE, national_id TEXT NOT NULL, date_of_birth TEXT NOT NULL, hired_on TEXT NOT NULL, salary NUMERIC NOT NULL);
WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < 40)
INSERT INTO employees SELECT i, 1 + i % 5, CASE WHEN i > 5 THEN 1 + i % 5 END, f.first, l.last, lower(f.first || '.' || l.last) || i || '@example.com',
  printf('000-00-%04d', i), date('1965-01-01', (i * 263) || ' days'), date('2015-01-01', (i * 71) || ' days'), 32000 + (i * 7919) % 48000
FROM s JOIN names f ON f.n = i % 11 JOIN names l ON l.n = (i * 3 + 2) % 11;

CREATE TABLE customers (id INTEGER PRIMARY KEY, full_name TEXT NOT NULL, email TEXT NOT NULL, phone TEXT, date_of_birth TEXT, country TEXT NOT NULL, created_at TEXT NOT NULL, ip_address TEXT, notes TEXT);
WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < 500)
INSERT INTO customers SELECT i, f.first || ' ' || l.last, lower(f.first || '.' || l.last) || i || '@example.com', CASE WHEN i % 9 THEN printf('+1-202-555-01%02d', i % 100) END,
  date('1950-01-01', (i * 41) || ' days'), CASE i % 4 WHEN 0 THEN 'VN' WHEN 1 THEN 'AU' WHEN 2 THEN 'NZ' ELSE 'DE' END, datetime('2023-01-01', (i * 37) || ' hours'),
  '192.0.2.' || (i % 254 + 1), CASE WHEN i % 25 = 0 THEN 'Prefers a call in the morning' END
FROM s JOIN names f ON f.n = i % 11 JOIN names l ON l.n = (i / 11 + i) % 11;
DROP TABLE names;

CREATE TABLE addresses (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers (id), kind TEXT NOT NULL CHECK (kind IN ('home', 'billing')), street_address TEXT NOT NULL, city TEXT NOT NULL, postal_code TEXT NOT NULL);
INSERT INTO addresses SELECT id, id, 'home', (id % 180 + 1) || ' Sample Street', CASE country WHEN 'VN' THEN 'Hanoi' WHEN 'AU' THEN 'Sydney' WHEN 'NZ' THEN 'Auckland' ELSE 'Berlin' END, printf('%05d', 10000 + id) FROM customers;
INSERT INTO addresses (customer_id, kind, street_address, city, postal_code) SELECT customer_id, 'billing', 'PO Box ' || customer_id, city, postal_code FROM addresses WHERE customer_id % 5 = 0;
CREATE INDEX ix_addresses_customer ON addresses (customer_id);

CREATE TABLE categories (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
INSERT INTO categories VALUES (1, 'Coffee'), (2, 'Tea'), (3, 'Mugs'), (4, 'Equipment'), (5, 'Snacks');

CREATE TABLE products (id INTEGER PRIMARY KEY, category_id INTEGER NOT NULL REFERENCES categories (id), sku TEXT NOT NULL UNIQUE, name TEXT NOT NULL, price NUMERIC NOT NULL, stock INTEGER NOT NULL, discontinued INTEGER NOT NULL DEFAULT 0);
WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < 60)
INSERT INTO products SELECT i, c.id, printf('SKU-%04d', i), c.name || ' no. ' || i, round(3 + (i * 137 % 900) / 10.0, 2), i * 53 % 200, i % 20 = 0 FROM s JOIN categories c ON c.id = 1 + i % 5;
CREATE INDEX ix_products_category ON products (category_id);

-- No index on customer_id, for explain_sql to find.
CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers (id), employee_id INTEGER REFERENCES employees (id), ordered_at TEXT NOT NULL, status TEXT NOT NULL CHECK (status IN ('new', 'paid', 'shipped', 'cancelled')));
WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < 3000)
INSERT INTO orders SELECT i, 1 + (i * 271) % 500, CASE WHEN i % 3 THEN 1 + i % 40 END, datetime('2024-01-01', (i * 5) || ' hours'), CASE WHEN i % 17 = 0 THEN 'cancelled' WHEN i > 2900 THEN 'new' WHEN i > 2700 THEN 'paid' ELSE 'shipped' END FROM s;
CREATE INDEX ix_orders_ordered_at ON orders (ordered_at);

CREATE TABLE order_items (order_id INTEGER NOT NULL REFERENCES orders (id), line INTEGER NOT NULL, product_id INTEGER NOT NULL REFERENCES products (id), quantity INTEGER NOT NULL, unit_price NUMERIC NOT NULL, PRIMARY KEY (order_id, line)) WITHOUT ROWID;
WITH RECURSIVE l(line) AS (SELECT 1 UNION ALL SELECT line + 1 FROM l WHERE line < 4)
INSERT INTO order_items SELECT o.id, l.line, p.id, 1 + (o.id + l.line) % 5, p.price FROM orders o JOIN l ON l.line <= 1 + o.id % 4 JOIN products p ON p.id = 1 + (o.id * 7 + l.line * 13) % 60;
CREATE INDEX ix_order_items_product ON order_items (product_id);

CREATE TABLE payments (id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL UNIQUE REFERENCES orders (id), method TEXT NOT NULL, card_number TEXT, amount NUMERIC NOT NULL, paid_at TEXT NOT NULL);
INSERT INTO payments (order_id, method, card_number, amount, paid_at)
SELECT o.id, CASE WHEN o.id % 3 THEN 'card' ELSE 'transfer' END, CASE WHEN o.id % 3 THEN printf('000000000000%04d', o.id) END, round(sum(i.quantity * i.unit_price), 2), datetime(o.ordered_at, '2 hours')
FROM orders o JOIN order_items i ON i.order_id = o.id WHERE o.status IN ('paid', 'shipped') GROUP BY o.id;

CREATE TABLE reviews (id INTEGER PRIMARY KEY, product_id INTEGER NOT NULL REFERENCES products (id), customer_id INTEGER NOT NULL REFERENCES customers (id), rating INTEGER NOT NULL CHECK (rating BETWEEN 1 AND 5), comment TEXT);
WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM s WHERE i < 400)
INSERT INTO reviews SELECT i, 1 + i * 7 % 60, 1 + i * 13 % 500, 1 + (i * i) % 5, CASE i % 3 WHEN 0 THEN 'Would buy again' WHEN 1 THEN 'Arrived late' END FROM s;

CREATE VIEW order_totals AS SELECT o.id AS order_id, o.customer_id, o.status, round(sum(i.quantity * i.unit_price), 2) AS total FROM orders o JOIN order_items i ON i.order_id = o.id GROUP BY o.id;
