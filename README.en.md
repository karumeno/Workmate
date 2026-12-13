[简体中文](README.md) · **English** · [Español](README.es.md)

# Workmate | AI that spots what needs doing and gets the work started

AI can draft a follow-up email in seconds. But who notices on Thursday afternoon that a quote due Friday still hasn't arrived?

**We believe the future of office work begins when AI can spot a task and start preparing for it before anyone has to ask.** By the time you sit down to work, the relevant emails, supporting documents and a first draft should be ready for review. You decide what to do and what to send.

That's why we're building Workmate, a local email workspace for Windows. The tasks most likely to slip through the cracks are often the ones you never thought to give an AI assistant.

## Imagine opening Workmate on Thursday afternoon

On Monday, you asked three suppliers for quotes by noon on Friday. One started a new email thread. Another sent a scanned document. The third replied with a single word, “Received.”

Here's the kind of briefing we want Workmate to prepare for you. The example is fictional.

> **Quotes due Friday at noon · Two follow-ups needed**
>
> | Supplier | What the correspondence shows | Suggested next step |
> | --- | --- | --- |
> | A | The quote includes transport, loading and unloading. | Include it in the comparison. |
> | B | A footnote on the scan says loading and unloading cost extra. | Ask for those charges before comparing totals. |
> | C | The supplier acknowledged the request on Tuesday. No quote appears in the subsequent emails. | Follow up today while there's still time to respond. |
>
> **Ready for your review** — a comparison table, a request for clarification for B and a reminder for C.

All three suppliers replied. Only one gave you a complete price. That distinction matters when you're deciding whom to hire. You can open the original messages and attachments, check the figures and decide whether to extend the deadline or negotiate different terms.

## From L2 to L3: Who spots the next task?

Borrowing the idea of automation levels from self-driving cars, we use five levels to describe who notices the work, who prepares it and who makes the decision.

| Level | How work gets done | In the quotation example |
| --- | --- | --- |
| L1 | Information assistance | You ask AI to explain a pricing term. |
| L2 | Task assistance | You collect the quotes and ask AI to compare them and draft reminders. |
| **L3** | **Conditional automation** | **AI tracks your request, spots missing information and prepares the comparison and drafts for your approval.** |
| L4 | High automation | AI sends routine reminders within limits you set and brings exceptions to you. |
| L5 | Full automation | AI identifies the need, makes decisions and completes the work independently. |

**Workmate focuses on the move from L2 to L3.** You define the projects you own, the commitments to track and the situations that deserve your attention. A new message, an approaching deadline or an unanswered request can then prompt the next round of preparation. People retain responsibility for sending messages, granting approvals and submitting final work.

## Why start with email?

Monday's request may be in your Sent folder, Wednesday's change buried in a reply and the final terms on the last page of an attachment. Bringing those pieces together gives AI the context to work out what changed and who needs to act.

- **For the person doing the work**, the day can start with a short list of decisions. When it's time to write a weekly report, the original request, commitments and evidence of delivery are together.
- **For managers**, access to the underlying correspondence within their permissions can reveal a stalled project while there's still time to help.
- **For teams**, a lesson learned during review can become a reusable instruction. “Check whether loading and unloading are included” can guide the next person who handles a quote.

## What you can do today

1. **Find the full story.** Sync a mailbox or import local mail. Browse by topic and reply chain. Install optical character recognition (OCR) to search scanned documents.
2. **Have AI look for work regularly.** Authorize an AI assistant and schedule it to review incoming mail for action items, meetings and deadlines. Select **为我追踪** (Track for me) on a message to have the assistant check progress in subsequent reviews.
3. **Request a deliverable.** Select **AI处理** (Process with AI) and ask, for example, “Compare the quotes, flag missing charges and draft a separate email for each supplier.” Workmate passes the task to WorkBuddy. Open **AI 工作清单** (AI task list) to check progress, review the result and download files.

Scheduled reviews require an authorized assistant and a schedule. Today, you initiate specific deliverables such as comparison tables and draft emails. Our goal is for the assistant to prepare them automatically when conditions you define are met.

## Getting started

On Windows x64 with the .NET 8 SDK, run this command in PowerShell from the repository root.

```powershell
dotnet run --project src/Workmate.App -- --data-root "$env:LOCALAPPDATA\WorkmateDemo" --port 9393
```

Open the [local workspace](http://127.0.0.1:9393/) and import a test email. See the [build guide](SOURCE_PACKAGE_README.md) and [setup instructions](docs/首次设置与任务中心.md) in Chinese for optional components and mailbox settings.

## Data and licensing

Workmate stores mail and attachments in the local folder you choose. Optional cloud sync transfers encrypted packages. An authorized external assistant can process the content its tools return. Check its permissions before granting access to work material.

Workmate's own code is available under the [MIT License](LICENSE). Third-party components retain their respective licenses.
