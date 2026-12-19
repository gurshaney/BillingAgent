using Anthropic;
using Anthropic.Models.Messages;

namespace BillingAgent;

/// <summary>
/// The agent loop. This is the whole "agent" part of the project:
///
///   1. Send the conversation + the tool list to Claude.
///   2. If Claude answers with plain text (stop_reason = "end_turn"), we're done.
///   3. If Claude asks for tools (stop_reason = "tool_use"), run each one in C#,
///      append the results to the conversation, and go back to step 1.
///
/// Everything else (memory, planning, retries) is built on top of this loop.
/// </summary>
public class Agent(AnthropicClient client, BillingTools tools)
{
    // Opus 5.5 is the current default model. Thinking is always on for it;
    // "effort" controls how hard it thinks. Medium is a good start for an
    // agent like this; try Low to see it get faster and terser.
    private const string Model = "claude-opus-5-5";

    // A safety net: stop after this many round trips even if Claude keeps calling tools.
    private const int MaxTurns = 10;

    private const string SystemPrompt =
        """
        You are a billing assistant for a small accounts-payable team.

        When you are given invoice text:
        1. Read it and call extract_invoice with the vendor, invoice number, amount, currency and due date.
           If it returns validation errors, fix the fields and call it again.
        2. Call check_duplicate_invoice. If it is a duplicate, stop and explain why. Do not pay it.
        3. Only if the user asked you to pay it, call mark_paid with the invoice id and the exact amount.

        Use find_customer when the user asks about a customer account.
        Never invent ids or amounts: use only what the tools return.
        Finish with a short summary of what you did.
        """;

    // The conversation so far. Claude has no memory between requests:
    // every call sends the full history again.
    private readonly List<MessageParam> _messages = [];

    public async Task<string> RunAsync(string userInput)
    {
        _messages.Add(new UserMessageParam { Content = userInput });

        for (int turn = 1; turn <= MaxTurns; turn++)
        {
            // ---- 1. Ask Claude what to do next ----------------------------------
            Message response = await client.Messages.Create(new MessageCreateParams
            {
                Model = Model,
                MaxTokens = 16000,
                System = SystemPrompt,
                Tools = [.. BillingTools.Definitions],
                OutputConfig = new OutputConfig { Effort = Effort.Medium },
                Messages = _messages,
            });

            // Always add Claude's reply to the history, unchanged. Wrapping each
            // block's raw JSON keeps tool_use and thinking blocks exactly as the
            // API sent them, which the next request requires.
            _messages.Add(new AssistantMessageParam
            {
                Content = response.Content.Select(b => new ContentBlockParam(b.Json)).ToList(),
            });

            // Print any text Claude wrote this turn, so you can follow its reasoning out loud.
            foreach (var text in response.Content.Select(b => b.Value).OfType<TextBlock>())
                Console.WriteLine($"\n[claude] {text.Text}");

            // ---- 2. Decide what happens based on why Claude stopped -------------
            switch (response.StopReason?.Raw())
            {
                case "tool_use":
                    break; // handled below

                case "end_turn":
                    return LastText(response);

                case "refusal":
                    return "Claude declined this request. " + (response.StopDetails?.Explanation ?? "");

                case "max_tokens":
                    return "Claude ran out of output tokens before finishing. Try raising MaxTokens.";

                default:
                    return $"Stopped for an unexpected reason: {response.StopReason?.Raw()}";
            }

            // ---- 3. Run every tool Claude asked for -----------------------------
            // Claude may ask for several tools in one turn. Every tool_use needs a
            // matching tool_result, and all results go back in ONE user message.
            List<ContentBlockParam> results = [];
            foreach (var toolUse in response.Content.Select(b => b.Value).OfType<ToolUseBlock>())
            {
                Console.WriteLine($"[tool]   {toolUse.Name}({string.Join(", ", toolUse.Input.Select(kv => $"{kv.Key}={kv.Value}"))})");

                var (result, isError) = tools.Execute(toolUse.Name, toolUse.Input);

                Console.WriteLine($"[result] {(isError ? "ERROR: " : "")}{result}");
                results.Add(new ToolResultBlockParam
                {
                    ToolUseID = toolUse.ID,
                    Content = result,
                    IsError = isError,
                });
            }

            _messages.Add(new UserMessageParam { Content = results });
            // ...and loop: Claude now sees the results and decides the next step.
        }

        return $"Stopped after {MaxTurns} turns without finishing.";
    }

    private static string LastText(Message response) =>
        string.Join("\n", response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
}
