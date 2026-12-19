using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic.Models.Messages;

namespace BillingAgent;

/// <summary>
/// The "hands" of the agent.
///
/// Claude never touches your data directly. It can only ask you to run one of
/// these tools by sending a <c>tool_use</c> block with a name and JSON input.
/// Your code decides whether to run it, runs it, and sends the result back.
///
/// That split is the most important idea in agent building:
///   * The MODEL decides WHAT to do (which tool, with which arguments).
///   * Your CODE decides WHETHER it is allowed and does the real work.
/// So every rule that matters (amounts, duplicates, who can be paid) is
/// enforced here in C#, not in the prompt. A prompt is a suggestion; code is a rule.
///
/// The "database" below is an in-memory fake so you can run everything offline.
/// Swap it for your real billing system once the loop makes sense to you.
/// </summary>
public class BillingTools
{
    // ---- Business rules, enforced in code -------------------------------------

    /// <summary>Largest single invoice we accept without a human looking at it.</summary>
    public const decimal MaxInvoiceAmount = 50_000m;

    // ---- Fake data store ------------------------------------------------------

    private readonly List<Customer> _customers =
    [
        new("CUST-001", "Acme Corp", "billing@acme.example"),
        new("CUST-002", "Globex Ltd", "ap@globex.example"),
        new("CUST-003", "Initech", "accounts@initech.example"),
    ];

    private readonly List<Invoice> _invoices =
    [
        // One invoice already on file, so you can watch the duplicate check fire.
        new("INV-1000", "Acme Corp", "A-17", 1200.00m, new DateOnly(2027, 1, 15), InvoiceStatus.OnFile),
    ];

    private int _nextInvoiceNumber = 1001;

    // ---- Tool definitions (what Claude sees) ----------------------------------

    /// <summary>
    /// The tool list sent with every request. Claude reads the name, the
    /// description and the input schema to decide when and how to call each tool,
    /// so write descriptions the way you would brief a new colleague.
    /// </summary>
    public static IReadOnlyList<ToolUnion> Definitions =>
    [
        MakeTool(
            "extract_invoice",
            "Record the key fields you extracted from a piece of invoice text. "
                + "Call this once per invoice, after reading the text yourself. "
                + "Returns a draft invoice id, or a list of validation errors to fix.",
            new()
            {
                ["vendor"] = Prop("string", "Who issued the invoice, e.g. 'Acme Corp'."),
                ["vendor_invoice_number"] = Prop("string", "The invoice number printed on the invoice, or an empty string if there is none."),
                ["amount"] = Prop("number", "Total amount due, as a plain number with no currency symbol, e.g. 1200.50."),
                ["currency"] = Prop("string", "Three-letter currency code, e.g. 'USD'."),
                ["due_date"] = Prop("string", "Due date in YYYY-MM-DD format."),
            },
            ["vendor", "vendor_invoice_number", "amount", "currency", "due_date"]),

        MakeTool(
            "find_customer",
            "Look up a customer account by (part of) its name. "
                + "Returns matching customers with their ids.",
            new() { ["name"] = Prop("string", "Full or partial customer name.") },
            ["name"]),

        MakeTool(
            "check_duplicate_invoice",
            "Check whether an invoice from this vendor with this invoice number or amount is already on file. "
                + "Always call this before marking anything as paid.",
            new()
            {
                ["vendor"] = Prop("string", "Vendor name."),
                ["vendor_invoice_number"] = Prop("string", "Invoice number printed on the invoice, or an empty string."),
                ["amount"] = Prop("number", "Total amount due."),
            },
            ["vendor", "vendor_invoice_number", "amount"]),

        MakeTool(
            "mark_paid",
            "Mark a draft invoice as paid. The amount must exactly match the invoice amount on file.",
            new()
            {
                ["invoice_id"] = Prop("string", "Our internal id, e.g. 'INV-1001', from extract_invoice."),
                ["amount"] = Prop("number", "The amount being paid."),
            },
            ["invoice_id", "amount"]),
    ];

    // ---- Tool execution (what your code does) ---------------------------------

    /// <summary>
    /// Runs one tool call and returns (text for Claude, whether it was an error).
    /// Errors are not exceptions here: they go back to Claude as a tool_result
    /// with is_error = true, so the model can read them and correct itself.
    /// </summary>
    public (string Result, bool IsError) Execute(string toolName, IReadOnlyDictionary<string, JsonElement> input)
    {
        try
        {
            return toolName switch
            {
                "extract_invoice" => ExtractInvoice(input),
                "find_customer" => FindCustomer(input),
                "check_duplicate_invoice" => CheckDuplicate(input),
                "mark_paid" => MarkPaid(input),
                _ => ($"Unknown tool '{toolName}'.", true),
            };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Missing or wrongly-typed input. Tell the model instead of crashing.
            return ($"Invalid input for {toolName}: {ex.Message}", true);
        }
    }

    private (string, bool) ExtractInvoice(IReadOnlyDictionary<string, JsonElement> input)
    {
        string vendor = input["vendor"].GetString()?.Trim() ?? "";
        string number = input["vendor_invoice_number"].GetString()?.Trim() ?? "";
        string currency = input["currency"].GetString()?.Trim().ToUpperInvariant() ?? "";
        string dueDateText = input["due_date"].GetString() ?? "";

        // Collect every problem at once so Claude can fix them in one retry.
        var errors = new List<string>();

        if (vendor.Length == 0)
            errors.Add("vendor is empty.");

        if (ValidateAmount(input["amount"], out decimal amount) is { } amountError)
            errors.Add(amountError);

        if (currency.Length != 3 || !currency.All(char.IsLetter))
            errors.Add($"currency '{currency}' is not a three-letter code.");

        if (!DateOnly.TryParseExact(dueDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly dueDate))
            errors.Add($"due_date '{dueDateText}' is not in YYYY-MM-DD format.");

        if (errors.Count > 0)
            return ("Validation failed:\n- " + string.Join("\n- ", errors), true);

        var invoice = new Invoice($"INV-{_nextInvoiceNumber++}", vendor, number, amount, dueDate, InvoiceStatus.Draft);
        _invoices.Add(invoice);
        return (JsonSerializer.Serialize(new { status = "draft_created", invoice }), false);
    }

    private (string, bool) FindCustomer(IReadOnlyDictionary<string, JsonElement> input)
    {
        string name = input["name"].GetString() ?? "";
        var matches = _customers
            .Where(c => c.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return matches.Count == 0
            ? ($"No customer matches '{name}'.", false) // "not found" is a valid answer, not an error
            : (JsonSerializer.Serialize(matches), false);
    }

    private (string, bool) CheckDuplicate(IReadOnlyDictionary<string, JsonElement> input)
    {
        string vendor = input["vendor"].GetString() ?? "";
        string number = input["vendor_invoice_number"].GetString() ?? "";
        if (ValidateAmount(input["amount"], out decimal amount) is { } amountError)
            return (amountError, true);

        var duplicates = FindDuplicates(vendor, number, amount, excludeId: null);
        return (JsonSerializer.Serialize(new { is_duplicate = duplicates.Count > 0, matches = duplicates }), false);
    }

    private (string, bool) MarkPaid(IReadOnlyDictionary<string, JsonElement> input)
    {
        string id = input["invoice_id"].GetString() ?? "";
        if (ValidateAmount(input["amount"], out decimal amount) is { } amountError)
            return (amountError, true);

        int index = _invoices.FindIndex(i => i.Id == id);
        if (index < 0)
            return ($"No invoice with id '{id}'.", true);

        Invoice invoice = _invoices[index];
        if (invoice.Status == InvoiceStatus.Paid)
            return ($"{id} is already paid.", true);

        // Don't rely on the prompt telling Claude to check for duplicates first:
        // enforce it here, so a skipped check can never lead to a double payment.
        var duplicates = FindDuplicates(invoice.Vendor, invoice.VendorInvoiceNumber, invoice.Amount, excludeId: id);
        if (duplicates.Count > 0)
            return ($"{id} looks like a duplicate of {string.Join(", ", duplicates.Select(d => d.Id))}. Payment refused.", true);

        // The guardrail that matters most: the model can't pay a different
        // amount than the one on file, however the conversation went.
        if (amount != invoice.Amount)
            return ($"Amount {amount} does not match the invoice amount {invoice.Amount}. Payment refused.", true);

        _invoices[index] = invoice with { Status = InvoiceStatus.Paid };
        return ($"{id} marked as paid ({amount}).", false);
    }

    /// <summary>
    /// Simple duplicate rule: same vendor AND (same invoice number OR same amount).
    /// Drafts are skipped, because the draft extract_invoice just created would
    /// otherwise always match itself.
    /// </summary>
    private List<Invoice> FindDuplicates(string vendor, string number, decimal amount, string? excludeId) =>
        _invoices
            .Where(i => i.Id != excludeId && i.Status != InvoiceStatus.Draft)
            .Where(i => i.Vendor.Equals(vendor, StringComparison.OrdinalIgnoreCase))
            .Where(i => (number.Length > 0 && i.VendorInvoiceNumber == number) || i.Amount == amount)
            .ToList();

    // ---- Validation helpers ---------------------------------------------------

    /// <summary>
    /// Checks an amount coming from the model. Returns an error message, or null if it is fine.
    /// Models are good at reading numbers but can still send 0, negatives,
    /// "1,200" as a string, or 1200.555. Never trust it blindly with money.
    /// </summary>
    private static string? ValidateAmount(JsonElement element, out decimal amount)
    {
        amount = 0;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDecimal(out amount))
            return $"amount must be a plain number, got {element.GetRawText()}.";
        if (amount <= 0)
            return $"amount must be greater than zero, got {amount}.";
        if (decimal.Round(amount, 2) != amount)
            return $"amount {amount} has more than two decimal places.";
        if (amount > MaxInvoiceAmount)
            return $"amount {amount} is over the {MaxInvoiceAmount} limit and needs a human to approve it.";
        return null;
    }

    // ---- Small helpers to keep the tool definitions readable ------------------

    private static Tool MakeTool(string name, string description, Dictionary<string, JsonElement> properties, List<string> required) =>
        new()
        {
            Name = name,
            Description = description,
            InputSchema = new() { Properties = properties, Required = required },
        };

    private static JsonElement Prop(string type, string description) =>
        JsonSerializer.SerializeToElement(new { type, description });
}

public record Customer(string Id, string Name, string Email);

[JsonConverter(typeof(JsonStringEnumConverter<InvoiceStatus>))]
public enum InvoiceStatus { Draft, OnFile, Paid }

public record Invoice(string Id, string Vendor, string VendorInvoiceNumber, decimal Amount, DateOnly DueDate, InvoiceStatus Status);
