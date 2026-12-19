# Billing Agent

A small, heavily commented C# project for learning how to build an AI agent with the Claude API.

You give it invoice text. Claude reads it, pulls out the vendor, amount and due date, checks for duplicates, and pays it if you asked, all by calling C# methods ("tools") that you control.

## Run it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and access to the Claude API.

Sign in once with the Anthropic CLI (`ant auth login`), or set an API key from the [Claude Console](https://platform.claude.com/):

```bash
export ANTHROPIC_API_KEY=sk-ant-...         # macOS / Linux
$env:ANTHROPIC_API_KEY = "sk-ant-..."       # Windows PowerShell
```

Never put the key in code or commit it. The SDK reads it from the environment.

```bash
cd src/BillingAgent
dotnet run
```

Press Enter to run the built-in sample invoice, or type your own request. Each run calls the API and costs a little.

## How an agent works

An agent is just a loop around one API call:

```
        ┌──────────────────────────────────────────────┐
        │                                              │
        ▼                                              │
 Send conversation + tool list to Claude               │
        │                                              │
        ▼                                              │
 Why did Claude stop?                                  │
   ├─ "end_turn"  → it's done. Show the answer.        │
   ├─ "tool_use"  → run each requested tool in C#,  ───┘
   │                add the results to the conversation
   ├─ "refusal"   → it declined. Show why.
   └─ "max_tokens"→ the answer was cut off.
```

The key idea: **the model decides what to do; your code decides whether it's allowed.** Claude never touches your data. It can only ask you to run a tool by name with some JSON arguments. You run it, and you can say no.

That's why the money rules live in C#, not in the prompt:

- `extract_invoice` rejects zero, negative, over-limit and more-than-two-decimals amounts, bad currency codes and bad dates, and sends all the errors back so Claude can fix them in one go.
- `mark_paid` refuses if the amount doesn't match the invoice on file exactly.
- `mark_paid` refuses if the invoice looks like a duplicate, even if Claude skipped the duplicate check.

A tool error is not an exception. It goes back to Claude as a `tool_result` with `is_error: true`, and Claude reads it and tries again.

## Project layout

| File | What it does |
|---|---|
| `src/BillingAgent/Program.cs` | Console prompt. Reads your request and hands it to the agent. |
| `src/BillingAgent/Agent.cs` | **The agent loop.** Start reading here. |
| `src/BillingAgent/BillingTools.cs` | The four tools: their definitions (what Claude sees) and their C# code (what actually runs), plus a fake in-memory database. |

The tools:

| Tool | Does |
|---|---|
| `extract_invoice` | Saves the vendor, invoice number, amount, currency and due date Claude read from the text, as a draft invoice. |
| `find_customer` | Looks up a customer by name in the fake customer list. |
| `check_duplicate_invoice` | Checks whether an invoice from that vendor with that number or amount is already on file. |
| `mark_paid` | Pays a draft invoice, if the amount matches and it isn't a duplicate. |

## Things to try

1. Run the sample. Watch the `[tool]` and `[result]` lines to see each step of the loop.
2. Ask it to pay an Acme Corp invoice for $1,200.00, number A-17. The duplicate check stops it, because that invoice is already on file.
3. Give it an invoice for $75,000. The amount limit in `BillingTools.cs` refuses it.
4. Ask "Which customers do we have with 'corp' in the name?" It uses `find_customer` instead.
5. Change `Effort.Medium` to `Effort.Low` in `Agent.cs` and compare speed and output.
6. Add your own tool, for example `send_payment_reminder(customer_id)`: add a definition to `Definitions` and a case to `Execute`. That's all it takes.

## Where to go next

- **Real data:** replace the lists in `BillingTools.cs` with your database or billing API.
- **Human approval:** before running `mark_paid`, print the call and ask "approve? (y/n)". Owning the loop makes this easy.
- **Streaming:** show Claude's text as it's written instead of waiting for each full reply.
- **Refusal fallbacks:** the API can retry a declined request on another model automatically (a beta feature).
- **Managed Agents:** once the loop makes sense, Anthropic's Managed Agents can run the loop and host the tools' sandbox for you.

Docs: [Tool use](https://platform.claude.com/docs/en/agents-and-tools/tool-use/overview) · [C# SDK](https://github.com/anthropics/anthropic-sdk-csharp)
