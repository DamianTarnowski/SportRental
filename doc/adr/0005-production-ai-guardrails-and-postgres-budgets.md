# ADR-0005: Production AI Governance — `<tool_data>` Fencing, SHA-256 Write Confirmation & Multi-Instance PostgreSQL USD Budgets

- **Status:** Accepted (2026)
- **Context:** Partner staff interact with a conversational and voice-enabled AI operations copilot (`gpt-6.1-sol-eu` text/vision + `gpt-6-luna-eu` WebRTC Realtime via `Ziarno 0.1.0-eduedu.55`) capable of querying CRM/rental data and proposing operational state changes.

## Problem

Integrating tool-calling LLMs directly into a multi-tenant B2B system introduces four acute risks:
1. **Indirect Prompt Injection:** Malicious text submitted by a public customer in rental notes or contact fields could instruct the assistant to mutate records or exfiltrate data when read by staff.
2. **Confused-Deputy Write Execution:** An assistant could propose benign parameters in prose while passing different arguments on tool execution.
3. **Unbounded Multi-Instance Token Spend:** In-memory rate counters reset on restarts and drift across instances, risking runaway tenant API bills.
4. **GDPR Right to Erasure:** Deleting an employee or customer account must scrub personal identifiers from AI telemetry without erasing the rental shop's corporate cost ledger.

## Decision

1. **SHA-256 Pinned SDK Closure:** All 12 `Ziarno` packages in `ziarno-packages/` are verified against SHA-256 hashes in `nuget/pakiety.props` (`VerifyPinnedZiarnoPackages`) before every build.
2. **Untrusted Data Fencing & Heuristic Injection Guard:** All 21 tools in `Toolbox` (`3` source-generated `[ZiarnoTool]` + `18` domain tools) wrap database outputs in `<tool_data>` untrusted boundaries (`UntrustedData.Instructions`), `<ZiarnoPageContext>` redacts sensitive URL parameters across all 22 partner screens, and `SportRentalHeuristicInjectionGuard` enforces `InjectionResponse.WarnAndHoldWrites` with `AuditLogs` alerts.
3. **Hash-Bound Human-in-the-Loop Writes (`WriteToolService`):** Default tenant policy is `AiWriteMode.Suggest`. Initial tool invocation records `PendingWriteProposal(RequestId, PayloadSha256)` in cache without mutating state; subsequent `confirm: true` execution succeeds **only** if the canonical payload SHA-256 matches the approved proposal, routing mutations through `IRentalLifecycleService` and `IAuditLogger`.
4. **PostgreSQL Budgets in `Europe/Warsaw` & GDPR Anonymization:** `PostgresLlmBudget` and `PostgresUsageSink` (`ziarno_usage` schema) enforce atomic daily and monthly USD limits per tenant/user (`HTTP 429` + `ReportRefusal("ai.budget.exceeded")`), and `AnonymizeUserAsync` nulls out `user_id` upon GDPR account deletion while preserving tenant spend totals.

## Consequences & Trade-Offs

- **Positive:** Deterministic protection against indirect prompt injection and runaway LLM bills, full auditability, and zero-network testability in `kombajn gate` (`ModelTransportAttempts == 0` on pre-flight budget refusals).
- **Verification:** `Etap3ZiarnoKombajnPostgresTests.cs`, `Etap22Ziarno50DeepIntegrationPostgresTests.cs`, and `DesignSystemRegressionTests.cs` (`PartnerAdminRoutedPages_AllExposeZiarnoPageContext`).
