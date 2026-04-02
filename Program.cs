using Npgsql;
using System.Diagnostics;
using System.Globalization;
using System.Net;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

var connectionString = builder.Configuration.GetConnectionString("Supabase");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "Missing ConnectionStrings:Supabase. Configure appsettings, user secrets, or environment variable ConnectionStrings__Supabase.");
}

using (var initConnection = CreateConnection(connectionString))
{
    initConnection.Open();
    VerifyDatabaseReachable(initConnection);
    SeedMissingOrderPredictions(initConnection);
}

app.MapGet("/", (HttpRequest request) =>
{
    return GetCurrentCustomerId(request) is null
        ? Results.Redirect("/select-customer")
        : Results.Redirect("/dashboard");
});

app.MapGet("/select-customer", () =>
{
    using var connection = CreateConnection(connectionString);
    connection.Open();
    var customers = LoadCustomers(connection);
    var html = BuildSelectCustomerHtml(customers, null);
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapPost("/select-customer", async (HttpRequest request, HttpResponse response) =>
{
    var form = await request.ReadFormAsync();
    if (!long.TryParse(form["customer_id"], out var customerId))
    {
        using var connection = CreateConnection(connectionString);
        connection.Open();
        var customers = LoadCustomers(connection);
        var html = BuildSelectCustomerHtml(customers, "Please choose a valid customer.");
        return Results.Content(html, "text/html; charset=utf-8");
    }

    using (var connection = CreateConnection(connectionString))
    {
        connection.Open();
        using var verifyCommand = connection.CreateCommand();
        verifyCommand.CommandText = "SELECT COUNT(*) FROM customers WHERE customer_id = @id;";
        verifyCommand.Parameters.AddWithValue("id", customerId);
        var exists = Convert.ToInt64(verifyCommand.ExecuteScalar() ?? 0) > 0;
        if (!exists)
        {
            var customers = LoadCustomers(connection);
            var html = BuildSelectCustomerHtml(customers, "Selected customer does not exist.");
            return Results.Content(html, "text/html; charset=utf-8");
        }
    }

    response.Cookies.Append(
        "customer_id",
        customerId.ToString(CultureInfo.InvariantCulture),
        new CookieOptions { HttpOnly = true, IsEssential = true, SameSite = SameSiteMode.Lax });

    return Results.Redirect("/dashboard");
});

app.MapGet("/dashboard", (HttpRequest request) =>
{
    var customerId = GetCurrentCustomerId(request);
    if (customerId is null)
    {
        return Results.Redirect("/select-customer");
    }

    using var connection = CreateConnection(connectionString);
    connection.Open();
    var customer = GetCustomer(connection, customerId.Value);
    if (customer is null)
    {
        return Results.Redirect("/select-customer");
    }

    var summary = GetCustomerSummary(connection, customerId.Value);
    var recentOrders = GetRecentOrdersForCustomer(connection, customerId.Value, 8);
    var html = BuildDashboardHtml(customer, summary, recentOrders);
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapGet("/place-order", (HttpRequest request) =>
{
    var customerId = GetCurrentCustomerId(request);
    if (customerId is null)
    {
        return Results.Redirect("/select-customer");
    }

    using var connection = CreateConnection(connectionString);
    connection.Open();
    var customer = GetCustomer(connection, customerId.Value);
    if (customer is null)
    {
        return Results.Redirect("/select-customer");
    }

    var products = GetActiveProducts(connection);
    var html = BuildPlaceOrderHtml(customer, products, null);
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapPost("/place-order", async (HttpRequest request) =>
{
    var customerId = GetCurrentCustomerId(request);
    if (customerId is null)
    {
        return Results.Redirect("/select-customer");
    }

    var form = await request.ReadFormAsync();
    var paymentMethod = string.IsNullOrWhiteSpace(form["payment_method"])
        ? "card"
        : form["payment_method"].ToString().Trim();

    using var connection = CreateConnection(connectionString);
    connection.Open();
    var customer = GetCustomer(connection, customerId.Value);
    if (customer is null)
    {
        return Results.Redirect("/select-customer");
    }

    var products = GetActiveProducts(connection);
    var selectedItems = BuildSelectedOrderItems(form, products);
    if (selectedItems.Count == 0)
    {
        var errorHtml = BuildPlaceOrderHtml(customer, products, "Select at least one item quantity greater than 0.");
        return Results.Content(errorHtml, "text/html; charset=utf-8");
    }

    using var tx = connection.BeginTransaction();
    try
    {
        var subtotal = selectedItems.Sum(i => i.LineTotal);
        var shippingFee = subtotal >= 100m ? 0m : 8.99m;
        var taxAmount = Math.Round(subtotal * 0.08m, 2);
        var total = subtotal + shippingFee + taxAmount;
        var nowText = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        using var insertOrder = connection.CreateCommand();
        insertOrder.Transaction = tx;
        insertOrder.CommandText = """
            INSERT INTO orders (
              customer_id,
              order_datetime,
              billing_zip,
              shipping_zip,
              shipping_state,
              payment_method,
              device_type,
              ip_country,
              promo_used,
              promo_code,
              order_subtotal,
              shipping_fee,
              tax_amount,
              order_total,
              risk_score,
              is_fraud,
              order_timestamp,
              total_value,
              fulfilled
            )
            VALUES (
              @customerId,
              @orderDatetime,
              @billingZip,
              @shippingZip,
              @shippingState,
              @paymentMethod,
              @deviceType,
              @ipCountry,
              0,
              NULL,
              @subtotal,
              @shippingFee,
              @taxAmount,
              @orderTotal,
              0.05,
              0,
              @orderTimestamp,
              @totalValue,
              0
            )
            RETURNING order_id;
            """;
        insertOrder.Parameters.AddWithValue("customerId", customer.CustomerId);
        insertOrder.Parameters.AddWithValue("orderDatetime", nowText);
        insertOrder.Parameters.AddWithValue("billingZip", customer.ZipCode ?? "00000");
        insertOrder.Parameters.AddWithValue("shippingZip", customer.ZipCode ?? "00000");
        insertOrder.Parameters.AddWithValue("shippingState", customer.State ?? "NA");
        insertOrder.Parameters.AddWithValue("paymentMethod", paymentMethod);
        insertOrder.Parameters.AddWithValue("deviceType", "web");
        insertOrder.Parameters.AddWithValue("ipCountry", "US");
        insertOrder.Parameters.AddWithValue("subtotal", subtotal);
        insertOrder.Parameters.AddWithValue("shippingFee", shippingFee);
        insertOrder.Parameters.AddWithValue("taxAmount", taxAmount);
        insertOrder.Parameters.AddWithValue("orderTotal", total);
        insertOrder.Parameters.AddWithValue("orderTimestamp", nowText);
        insertOrder.Parameters.AddWithValue("totalValue", total);

        var orderId = Convert.ToInt64(insertOrder.ExecuteScalar(), CultureInfo.InvariantCulture);

        foreach (var item in selectedItems)
        {
            using var insertItem = connection.CreateCommand();
            insertItem.Transaction = tx;
            insertItem.CommandText = """
                INSERT INTO order_items (order_id, product_id, quantity, unit_price, line_total)
                VALUES (@orderId, @productId, @quantity, @unitPrice, @lineTotal);
                """;
            insertItem.Parameters.AddWithValue("orderId", orderId);
            insertItem.Parameters.AddWithValue("productId", item.ProductId);
            insertItem.Parameters.AddWithValue("quantity", item.Quantity);
            insertItem.Parameters.AddWithValue("unitPrice", item.UnitPrice);
            insertItem.Parameters.AddWithValue("lineTotal", item.LineTotal);
            insertItem.ExecuteNonQuery();
        }

        var probability = Math.Round(Math.Min(0.95m, 0.20m + (subtotal / 1200m)), 4);
        using var upsertPrediction = connection.CreateCommand();
        upsertPrediction.Transaction = tx;
        upsertPrediction.CommandText = """
            INSERT INTO order_predictions (order_id, late_delivery_probability, predicted_late_delivery, prediction_timestamp)
            VALUES (@orderId, @probability, @predictedLate, @predictionTimestamp)
            ON CONFLICT (order_id) DO UPDATE SET
              late_delivery_probability = excluded.late_delivery_probability,
              predicted_late_delivery = excluded.predicted_late_delivery,
              prediction_timestamp = excluded.prediction_timestamp;
            """;
        upsertPrediction.Parameters.AddWithValue("orderId", orderId);
        upsertPrediction.Parameters.AddWithValue("probability", probability);
        upsertPrediction.Parameters.AddWithValue("predictedLate", probability >= 0.65m ? (short)1 : (short)0);
        upsertPrediction.Parameters.AddWithValue("predictionTimestamp", nowText);
        upsertPrediction.ExecuteNonQuery();

        tx.Commit();
        return Results.Redirect($"/orders/{orderId}");
    }
    catch (Exception ex)
    {
        tx.Rollback();
        var errorHtml = BuildPlaceOrderHtml(customer, products, $"Order creation failed: {ex.Message}");
        return Results.Content(errorHtml, "text/html; charset=utf-8");
    }
});

app.MapGet("/orders", (HttpRequest request) =>
{
    var customerId = GetCurrentCustomerId(request);
    if (customerId is null)
    {
        return Results.Redirect("/select-customer");
    }

    using var connection = CreateConnection(connectionString);
    connection.Open();
    var customer = GetCustomer(connection, customerId.Value);
    if (customer is null)
    {
        return Results.Redirect("/select-customer");
    }

    var orders = GetRecentOrdersForCustomer(connection, customerId.Value, 100);
    var html = BuildOrdersHtml(customer, orders);
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapGet("/orders/{orderId:long}", (HttpRequest request, long orderId) =>
{
    var customerId = GetCurrentCustomerId(request);
    if (customerId is null)
    {
        return Results.Redirect("/select-customer");
    }

    using var connection = CreateConnection(connectionString);
    connection.Open();
    var customer = GetCustomer(connection, customerId.Value);
    if (customer is null)
    {
        return Results.Redirect("/select-customer");
    }

    var detail = GetOrderDetail(connection, customerId.Value, orderId);
    if (detail is null)
    {
        return Results.Content(BuildNotFoundHtml("Order not found for selected customer."), "text/html; charset=utf-8");
    }

    var html = BuildOrderDetailHtml(customer, detail);
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapGet("/warehouse/priority", () =>
{
    using var connection = CreateConnection(connectionString);
    connection.Open();
    SeedMissingOrderPredictions(connection);

    const string sql = """
        SELECT
          o.order_id,
          o.order_timestamp,
          o.total_value,
          o.fulfilled,
          c.customer_id,
          COALESCE(NULLIF(trim(concat_ws(' ', c.first_name, c.last_name)), ''), c.full_name) AS customer_name,
          p.late_delivery_probability,
          p.predicted_late_delivery,
          p.prediction_timestamp
        FROM orders o
        JOIN customers c ON c.customer_id = o.customer_id
        JOIN order_predictions p ON p.order_id = o.order_id
        WHERE o.fulfilled = 0
        ORDER BY p.late_delivery_probability DESC, o.order_timestamp ASC NULLS LAST
        LIMIT 50;
        """;

    var rows = new List<OrderPriorityRow>();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
        rows.Add(new OrderPriorityRow(
            reader.GetInt64(reader.GetOrdinal("order_id")),
            reader["order_timestamp"]?.ToString() ?? string.Empty,
            reader.GetDecimal(reader.GetOrdinal("total_value")),
            reader.GetInt64(reader.GetOrdinal("fulfilled")),
            reader.GetInt64(reader.GetOrdinal("customer_id")),
            reader["customer_name"]?.ToString() ?? string.Empty,
            reader.GetDouble(reader.GetOrdinal("late_delivery_probability")),
            reader.GetInt16(reader.GetOrdinal("predicted_late_delivery")),
            reader["prediction_timestamp"]?.ToString() ?? string.Empty
        ));
    }

    var html = BuildPriorityQueueHtml(rows);
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapPost("/scoring/run", () =>
{
    var scriptPath = Path.Combine(app.Environment.ContentRootPath, "jobs", "run_inference.py");
    if (!File.Exists(scriptPath))
    {
        return Results.Json(new { success = false, message = "Script not found", script = scriptPath }, statusCode: 400);
    }

    try
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "python3",
            Arguments = $"\"{scriptPath}\"",
            WorkingDirectory = app.Environment.ContentRootPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return Results.Json(new { success = false, message = "Failed to start python process." }, statusCode: 500);
        }

        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        return Results.Json(new
        {
            success = process.ExitCode == 0,
            exitCode = process.ExitCode,
            stdout,
            stderr,
            script = scriptPath
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new { success = false, message = ex.Message, script = scriptPath }, statusCode: 500);
    }
});

app.Run();

static NpgsqlConnection CreateConnection(string connectionString) => new(connectionString);

static void VerifyDatabaseReachable(NpgsqlConnection connection)
{
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT 1";
    command.ExecuteScalar();
}

static long? GetCurrentCustomerId(HttpRequest request)
{
    if (!request.Cookies.TryGetValue("customer_id", out var raw))
    {
        return null;
    }
    return long.TryParse(raw, out var customerId) ? customerId : null;
}

static List<CustomerOption> LoadCustomers(NpgsqlConnection connection)
{
    var rows = new List<CustomerOption>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT customer_id, full_name, email
        FROM customers
        ORDER BY customer_id
        LIMIT 500;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
        rows.Add(new CustomerOption(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
    }
    return rows;
}

static CustomerProfile? GetCustomer(NpgsqlConnection connection, long customerId)
{
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT customer_id, full_name, email, city, state, zip_code
        FROM customers
        WHERE customer_id = @id
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("id", customerId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
        return null;
    }

    return new CustomerProfile(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader["city"]?.ToString(),
        reader["state"]?.ToString(),
        reader["zip_code"]?.ToString());
}

static CustomerSummary GetCustomerSummary(NpgsqlConnection connection, long customerId)
{
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT
          COUNT(*) AS total_orders,
          COALESCE(SUM(COALESCE(total_value, order_total, 0.0)), 0.0) AS lifetime_value
        FROM orders
        WHERE customer_id = @customerId;
        """;
    command.Parameters.AddWithValue("customerId", customerId);
    using var reader = command.ExecuteReader();
    reader.Read();
    return new CustomerSummary(reader.GetInt64(0), reader.GetDecimal(1));
}

static List<OrderListRow> GetRecentOrdersForCustomer(NpgsqlConnection connection, long customerId, int limit)
{
    var rows = new List<OrderListRow>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT
          order_id,
          COALESCE(order_timestamp, order_datetime, '') AS order_timestamp,
          COALESCE(total_value, order_total, 0.0) AS total_value,
          COALESCE(fulfilled, 0) AS fulfilled
        FROM orders
        WHERE customer_id = @customerId
        ORDER BY COALESCE(order_timestamp, order_datetime) DESC NULLS LAST
        LIMIT @limit;
        """;
    command.Parameters.AddWithValue("customerId", customerId);
    command.Parameters.AddWithValue("limit", limit);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
        rows.Add(new OrderListRow(reader.GetInt64(0), reader.GetString(1), reader.GetDecimal(2), reader.GetInt64(3)));
    }
    return rows;
}

static List<ProductRow> GetActiveProducts(NpgsqlConnection connection)
{
    var rows = new List<ProductRow>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT product_id, sku, product_name, category, price
        FROM products
        WHERE is_active = 1
        ORDER BY product_name
        LIMIT 200;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
        rows.Add(new ProductRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetDecimal(4)));
    }
    return rows;
}

static List<SelectedOrderItem> BuildSelectedOrderItems(IFormCollection form, List<ProductRow> products)
{
    var selected = new List<SelectedOrderItem>();
    foreach (var product in products)
    {
        var key = $"qty_{product.ProductId}";
        if (!int.TryParse(form[key], out var quantity) || quantity <= 0)
        {
            continue;
        }

        var cappedQuantity = Math.Min(quantity, 99);
        selected.Add(new SelectedOrderItem(
            product.ProductId,
            product.ProductName,
            cappedQuantity,
            product.Price,
            product.Price * cappedQuantity));
    }

    return selected;
}

static OrderDetail? GetOrderDetail(NpgsqlConnection connection, long customerId, long orderId)
{
    using var orderCommand = connection.CreateCommand();
    orderCommand.CommandText = """
        SELECT
          order_id,
          customer_id,
          COALESCE(order_timestamp, order_datetime, '') AS order_timestamp,
          COALESCE(total_value, order_total, 0.0) AS total_value,
          COALESCE(fulfilled, 0) AS fulfilled
        FROM orders
        WHERE order_id = @orderId AND customer_id = @customerId
        LIMIT 1;
        """;
    orderCommand.Parameters.AddWithValue("orderId", orderId);
    orderCommand.Parameters.AddWithValue("customerId", customerId);

    using var orderReader = orderCommand.ExecuteReader();
    if (!orderReader.Read())
    {
        return null;
    }

    var header = new OrderListRow(
        orderReader.GetInt64(0),
        orderReader.GetString(2),
        orderReader.GetDecimal(3),
        orderReader.GetInt64(4));

    var items = new List<OrderItemRow>();
    using var itemCommand = connection.CreateCommand();
    itemCommand.CommandText = """
        SELECT
          oi.order_item_id,
          oi.product_id,
          p.product_name,
          oi.quantity,
          oi.unit_price,
          oi.line_total
        FROM order_items oi
        JOIN products p ON p.product_id = oi.product_id
        WHERE oi.order_id = @orderId
        ORDER BY oi.order_item_id;
        """;
    itemCommand.Parameters.AddWithValue("orderId", orderId);
    using var itemReader = itemCommand.ExecuteReader();
    while (itemReader.Read())
    {
        items.Add(new OrderItemRow(
            itemReader.GetInt64(0),
            itemReader.GetInt64(1),
            itemReader.GetString(2),
            itemReader.GetInt64(3),
            itemReader.GetDecimal(4),
            itemReader.GetDecimal(5)));
    }

    return new OrderDetail(header, items);
}

static void SeedMissingOrderPredictions(NpgsqlConnection connection)
{
    using var seed = connection.CreateCommand();
    seed.CommandText = """
        INSERT INTO order_predictions (order_id, late_delivery_probability, predicted_late_delivery, prediction_timestamp)
        SELECT
          o.order_id,
          ROUND((mod(o.order_id * 37, 100)::numeric / 100.0), 4)::double precision,
          CASE WHEN (mod(o.order_id * 37, 100)::numeric / 100.0) >= 0.65 THEN 1::smallint ELSE 0::smallint END,
          to_char(now() AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS')
        FROM orders o
        LEFT JOIN order_predictions p ON p.order_id = o.order_id
        WHERE p.order_id IS NULL;
        """;
    seed.ExecuteNonQuery();
}

static string PageShell(string title, string bodyHtml)
{
    return $$"""
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>{{WebUtility.HtmlEncode(title)}}</title>
          <style>
            body { font-family: Arial, sans-serif; margin: 0; padding: 1.2rem; background: #f8fafc; color: #111827; }
            .wrap { max-width: 1100px; margin: 0 auto; background: #fff; border: 1px solid #e5e7eb; border-radius: 10px; overflow: hidden; }
            header { background: #f3f4f6; border-bottom: 1px solid #e5e7eb; padding: 1rem 1.1rem; }
            .content { padding: 1rem 1.1rem; }
            h1, h2 { margin-top: 0; }
            nav a { margin-right: 0.8rem; color: #2563eb; text-decoration: none; font-weight: 600; }
            nav { margin-top: 0.5rem; }
            table { width: 100%; border-collapse: collapse; font-size: 0.95rem; }
            th, td { border-bottom: 1px solid #e5e7eb; padding: 0.55rem; text-align: left; }
            thead { background: #f9fafb; }
            .muted { color: #6b7280; font-size: 0.92rem; }
            .error { color: #b91c1c; font-weight: 700; }
            .pill { display: inline-block; border: 1px solid #cbd5e1; background: #f8fafc; border-radius: 999px; padding: 0.2rem 0.6rem; font-size: 0.85rem; }
            input, select, button { font-size: 0.95rem; padding: 0.45rem; }
            button { cursor: pointer; }
            .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 0.8rem; margin-bottom: 1rem; }
            .card { border: 1px solid #e5e7eb; border-radius: 8px; padding: 0.8rem; background: #fcfcfd; }
            .danger { color: #b91c1c; font-weight: 700; }
          </style>
        </head>
        <body>
          <div class="wrap">
            <header>
              <h1>{{WebUtility.HtmlEncode(title)}}</h1>
              <nav>
                <a href="/select-customer">Select Customer</a>
                <a href="/dashboard">Dashboard</a>
                <a href="/place-order">Place Order</a>
                <a href="/orders">Orders</a>
                <a href="/warehouse/priority">Warehouse Priority</a>
              </nav>
            </header>
            <div class="content">
              {{bodyHtml}}
            </div>
          </div>
        </body>
        </html>
        """;
}

static string BuildSelectCustomerHtml(List<CustomerOption> customers, string? errorMessage)
{
    var options = string.Join("", customers.Select(c =>
        $"<option value=\"{c.CustomerId}\">{WebUtility.HtmlEncode(c.FullName)} ({WebUtility.HtmlEncode(c.Email)})</option>"));
    var error = string.IsNullOrWhiteSpace(errorMessage) ? "" : $"<p class=\"error\">{WebUtility.HtmlEncode(errorMessage)}</p>";
    return PageShell("Select Customer", $$"""
        <p class="muted">Choose an existing customer to act as. The selected <code>customer_id</code> is stored in a cookie.</p>
        {{error}}
        <form method="post" action="/select-customer">
          <label for="customer_id">Customer:</label><br>
          <select id="customer_id" name="customer_id" required style="min-width: 450px; margin-top: 0.3rem;">
            {{options}}
          </select>
          <div style="margin-top: 0.8rem;">
            <button type="submit">Continue</button>
          </div>
        </form>
        """);
}

static string BuildDashboardHtml(CustomerProfile customer, CustomerSummary summary, List<OrderListRow> recentOrders)
{
    var orderRows = string.Join("", recentOrders.Select(o => $$"""
        <tr>
          <td><a href="/orders/{{o.OrderId}}">{{o.OrderId}}</a></td>
          <td>{{WebUtility.HtmlEncode(o.OrderTimestamp)}}</td>
          <td>{{o.TotalValue.ToString("F2", CultureInfo.InvariantCulture)}}</td>
          <td>{{(o.Fulfilled == 1 ? "Yes" : "No")}}</td>
        </tr>
        """));
    return PageShell("Customer Dashboard", $$"""
        <p><strong>{{WebUtility.HtmlEncode(customer.FullName)}}</strong> ({{WebUtility.HtmlEncode(customer.Email)}})</p>
        <div class="grid">
          <div class="card"><div class="muted">Customer ID</div><div>{{customer.CustomerId}}</div></div>
          <div class="card"><div class="muted">Total Orders</div><div>{{summary.TotalOrders}}</div></div>
          <div class="card"><div class="muted">Lifetime Value</div><div>{{summary.LifetimeValue.ToString("F2", CultureInfo.InvariantCulture)}}</div></div>
          <div class="card"><div class="muted">Region</div><div>{{WebUtility.HtmlEncode($"{customer.City}, {customer.State}")}}</div></div>
        </div>
        <h2>Recent Orders</h2>
        <table>
          <thead><tr><th>Order</th><th>Timestamp</th><th>Total</th><th>Fulfilled</th></tr></thead>
          <tbody>{{(string.IsNullOrEmpty(orderRows) ? "<tr><td colspan=\"4\" class=\"muted\">No orders yet.</td></tr>" : orderRows)}}</tbody>
        </table>
        <div style="margin-top: 1rem;">
          <form method="post" action="/scoring/run">
            <button type="submit">Run Scoring Job</button>
          </form>
        </div>
        """);
}

static string BuildPlaceOrderHtml(CustomerProfile customer, List<ProductRow> products, string? errorMessage)
{
    var productRows = string.Join("", products.Select(p => $$"""
        <tr>
          <td>{{WebUtility.HtmlEncode(p.Sku)}}</td>
          <td>{{WebUtility.HtmlEncode(p.ProductName)}}</td>
          <td>{{WebUtility.HtmlEncode(p.Category)}}</td>
          <td>{{p.Price.ToString("F2", CultureInfo.InvariantCulture)}}</td>
          <td><input type="number" min="0" max="99" step="1" name="qty_{{p.ProductId}}" value="0" style="width: 80px;"></td>
        </tr>
        """));

    var error = string.IsNullOrWhiteSpace(errorMessage) ? "" : $"<p class=\"error\">{WebUtility.HtmlEncode(errorMessage)}</p>";
    return PageShell("Place Order", $$"""
        <p>Placing order as <strong>{{WebUtility.HtmlEncode(customer.FullName)}}</strong> (Customer ID: {{customer.CustomerId}}).</p>
        {{error}}
        <form method="post" action="/place-order">
          <label for="payment_method">Payment Method:</label>
          <select id="payment_method" name="payment_method" style="margin-left: 0.5rem;">
            <option value="card">Card</option>
            <option value="wallet">Wallet</option>
            <option value="bank_transfer">Bank Transfer</option>
          </select>
          <h2 style="margin-top: 1rem;">Products</h2>
          <table>
            <thead><tr><th>SKU</th><th>Product</th><th>Category</th><th>Price</th><th>Quantity</th></tr></thead>
            <tbody>{{productRows}}</tbody>
          </table>
          <div style="margin-top: 1rem;">
            <button type="submit">Create Order</button>
          </div>
        </form>
        """);
}

static string BuildOrdersHtml(CustomerProfile customer, List<OrderListRow> orders)
{
    var rows = string.Join("", orders.Select(o => $$"""
        <tr>
          <td><a href="/orders/{{o.OrderId}}">{{o.OrderId}}</a></td>
          <td>{{WebUtility.HtmlEncode(o.OrderTimestamp)}}</td>
          <td>{{o.TotalValue.ToString("F2", CultureInfo.InvariantCulture)}}</td>
          <td>{{(o.Fulfilled == 1 ? "Yes" : "No")}}</td>
        </tr>
        """));
    return PageShell("Order History", $$"""
        <p><strong>{{WebUtility.HtmlEncode(customer.FullName)}}</strong> - order history</p>
        <table>
          <thead><tr><th>Order</th><th>Timestamp</th><th>Total</th><th>Fulfilled</th></tr></thead>
          <tbody>{{(string.IsNullOrEmpty(rows) ? "<tr><td colspan=\"4\" class=\"muted\">No orders found.</td></tr>" : rows)}}</tbody>
        </table>
        """);
}

static string BuildOrderDetailHtml(CustomerProfile customer, OrderDetail detail)
{
    var itemRows = string.Join("", detail.Items.Select(i => $$"""
        <tr>
          <td>{{i.OrderItemId}}</td>
          <td>{{WebUtility.HtmlEncode(i.ProductName)}}</td>
          <td>{{i.Quantity}}</td>
          <td>{{i.UnitPrice.ToString("F2", CultureInfo.InvariantCulture)}}</td>
          <td>{{i.LineTotal.ToString("F2", CultureInfo.InvariantCulture)}}</td>
        </tr>
        """));
    return PageShell($"Order {detail.Header.OrderId}", $$"""
        <p><strong>Customer:</strong> {{WebUtility.HtmlEncode(customer.FullName)}} ({{customer.CustomerId}})</p>
        <p>
          <span class="pill">Timestamp: {{WebUtility.HtmlEncode(detail.Header.OrderTimestamp)}}</span>
          <span class="pill">Total: {{detail.Header.TotalValue.ToString("F2", CultureInfo.InvariantCulture)}}</span>
          <span class="pill">Fulfilled: {{(detail.Header.Fulfilled == 1 ? "Yes" : "No")}}</span>
        </p>
        <h2>Line Items</h2>
        <table>
          <thead><tr><th>Item ID</th><th>Product</th><th>Qty</th><th>Unit Price</th><th>Line Total</th></tr></thead>
          <tbody>{{(string.IsNullOrEmpty(itemRows) ? "<tr><td colspan=\"5\" class=\"muted\">No line items found.</td></tr>" : itemRows)}}</tbody>
        </table>
        """);
}

static string BuildNotFoundHtml(string message)
{
    return PageShell("Not Found", $"<p class=\"error\">{WebUtility.HtmlEncode(message)}</p>");
}

static string BuildPriorityQueueHtml(IEnumerable<OrderPriorityRow> rows)
{
    var bodyRows = string.Join("", rows.Select(row => $$"""
        <tr>
          <td>{{row.OrderId}}</td>
          <td>{{WebUtility.HtmlEncode(row.OrderTimestamp)}}</td>
          <td>{{row.TotalValue.ToString("F2", CultureInfo.InvariantCulture)}}</td>
          <td>{{row.Fulfilled}}</td>
          <td>{{row.CustomerId}}</td>
          <td>{{WebUtility.HtmlEncode(row.CustomerName)}}</td>
          <td class="danger">{{row.LateDeliveryProbability.ToString("P2", CultureInfo.InvariantCulture)}}</td>
          <td>{{row.PredictedLateDelivery}}</td>
          <td>{{WebUtility.HtmlEncode(row.PredictionTimestamp)}}</td>
        </tr>
        """));

    return PageShell("Late Delivery Priority Queue", $$"""
        <p class="muted">Top 50 unfulfilled orders sorted by late-delivery risk. Database: Supabase (PostgreSQL).</p>
        <table>
          <thead>
            <tr>
              <th>Order ID</th><th>Order Timestamp</th><th>Total Value</th><th>Fulfilled</th><th>Customer ID</th>
              <th>Customer Name</th><th>Late Delivery Probability</th><th>Predicted Late Delivery</th><th>Prediction Timestamp</th>
            </tr>
          </thead>
          <tbody>{{(string.IsNullOrEmpty(bodyRows) ? "<tr><td colspan=\"9\" class=\"muted\">No matching orders found.</td></tr>" : bodyRows)}}</tbody>
        </table>
        """);
}

internal sealed record CustomerOption(long CustomerId, string FullName, string Email);
internal sealed record CustomerProfile(long CustomerId, string FullName, string Email, string? City, string? State, string? ZipCode);
internal sealed record CustomerSummary(long TotalOrders, decimal LifetimeValue);
internal sealed record ProductRow(long ProductId, string Sku, string ProductName, string Category, decimal Price);
internal sealed record SelectedOrderItem(long ProductId, string ProductName, int Quantity, decimal UnitPrice, decimal LineTotal);
internal sealed record OrderListRow(long OrderId, string OrderTimestamp, decimal TotalValue, long Fulfilled);
internal sealed record OrderItemRow(long OrderItemId, long ProductId, string ProductName, long Quantity, decimal UnitPrice, decimal LineTotal);
internal sealed record OrderDetail(OrderListRow Header, List<OrderItemRow> Items);
internal sealed record OrderPriorityRow(
    long OrderId,
    string OrderTimestamp,
    decimal TotalValue,
    long Fulfilled,
    long CustomerId,
    string CustomerName,
    double LateDeliveryProbability,
    short PredictedLateDelivery,
    string PredictionTimestamp
);
