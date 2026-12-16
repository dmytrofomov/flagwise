# ADR 0002 Â· Isolate inference from enforcement

**Accepted.** A slow provider must leave the report recoverable without tying up a message handler or database transaction.

[IPostAssessor](../../src/Services/Moderation/Moderation.Core/IPostAssessor.cs) receives post text. The [offline](../../src/Services/Moderation/Moderation.Api/Adapters/OfflineAssessor.cs) and [model](../../src/Services/Moderation/Moderation.Api/Adapters/LlmAssessor.cs) adapters implement the same [verdict contract](../forum-rules.md). Provider credentials, prompts, timeouts and parsing stay in the model adapter.

## Durable decisions

- Bind each report to `(PostId, RulesVersion, ConfigurationId)`. The [fingerprint](../../src/Services/Moderation/Moderation.Api/AssessmentConfiguration.cs) covers the rules, assessor or model snapshot, endpoint, prompt and policy. Preserve the binding on replay.
- Share one durable job or cached verdict per key. The [processor](../../src/Services/Moderation/Moderation.Api/AssessmentProcessor.cs) calls the assessor outside the transaction. Only the current lease owner may save a decision and enqueue replies atomically. See [concurrency guarantees](0003-ef-core-and-sql.md) and [recovery](../operations.md#inference-and-recovery).
- Caching limits repeated calls but can amplify a wrong verdict. A crash after inference can still incur another charge. Use provider idempotency where available.

## Changing the assessor

Compare candidates [offline](../ai-roadmap.md) without emitting `ReportsAssessed`. Before using scores, define a policy for thresholds, abstention and review. A review state requires a resolution event and an explicit correction procedure for votes and blocks. Changing models must never silently recount a report.
