using Anthropic;
using BillingAgent;

// The SDK reads your key from the ANTHROPIC_API_KEY environment variable
// (or from a profile saved by `ant auth login`). Never put a key in this file.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
{
    Console.WriteLine("Note: ANTHROPIC_API_KEY is not set. If you haven't run `ant auth login`, set it first:");
    Console.WriteLine("  export ANTHROPIC_API_KEY=sk-ant-...      (PowerShell: $env:ANTHROPIC_API_KEY=\"sk-ant-...\")");
}

var agent = new Agent(new AnthropicClient(), new BillingTools());

// A sample invoice to try first. Change the amount to 1200.00 and the
// number to A-17 to watch the duplicate check stop the payment.
const string SampleRequest =
    """
    Please process and pay this invoice:

    GLOBEX LTD - INVOICE #G-2291
    Issued: 1 December 2026
    Services: Cloud hosting, December
    Total due: $3,450.00 USD
    Payment due by: 31 December 2026
    """;

Console.WriteLine("Billing agent. Press Enter to run the sample invoice, type your own request, or 'exit' to quit.");

while (true)
{
    Console.Write("\n> ");
    string? input = Console.ReadLine();
    if (input is null || input.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
        break;

    if (string.IsNullOrWhiteSpace(input))
    {
        Console.WriteLine(SampleRequest);
        input = SampleRequest;
    }

    string answer = await agent.RunAsync(input);
    Console.WriteLine($"\n=== Final answer ===\n{answer}");
}
