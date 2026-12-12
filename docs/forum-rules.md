# Moderation rules and model contract

A verdict answers one question. Does the reported post break a forum rule? A `valid` verdict confirms a violation. A `rejected` verdict contributes no vote. See [reporting policy](assumptions.md) for counting and duplicates.

## Rules version 1

[ForumRules](../src/Services/Moderation/Moderation.Core/Rules.cs) supplies both `GET /rules` and the model instructions.

| ID | Violation | Offline detection |
| --- | --- | --- |
| R1 | The same external link appears at least three times. | Groups whitespace-separated HTTP(S) URLs by `Uri.AbsoluteUri`. |
| R2 | A URL contains a username and password. | Checks for a colon in `Uri.UserInfo`. R2 takes precedence over R1. |
| R3 | A direct threat of physical harm against another person. | Unsupported. See the [baseline results](ai-roadmap.md). |

The offline checker can miss links embedded in markup or punctuation. It makes no judgment about intent.

## Optional model endpoint

Use synthetic posts. Enabling the endpoint sends post text to the configured provider and can incur charges, including for retries. A post may itself contain sensitive information such as a URL with credentials.

Copy [.env.example](../.env.example) to `.env` and set these variables locally. Keep the key out of source control and command output.

| Variable | Meaning |
| --- | --- |
| `MODERATION_BASE_URL` | Blank selects `offline-structural-v1`. Otherwise supply an OpenAI-compatible base URL including `/v1`. Use HTTPS for remote providers. |
| `MODERATION_MODEL` | Model identifier. Pin a snapshot for comparisons. |
| `MODERATION_API_KEY` | Optional bearer token. |
| `MODERATION_TIMEOUT_SECONDS` | Per-request timeout, default 15 seconds. |

[Drain pending jobs](operations.md#inference-and-recovery) before switching configurations. Run `docker compose up -d moderation` after changes. See [ADR 0002](decisions/0002-moderation.md) for cache behavior. Clear the base URL and recreate the service to return to offline mode.

## Input and output boundaries

[LlmAssessor](../src/Services/Moderation/Moderation.Api/Adapters/LlmAssessor.cs) calls `POST /chat/completions` with `temperature: 0` and JSON mode. The system message contains the policy. The user message contains the post as a serialized `untrustedPost` value. The report reason never enters the prompt.

```json
{"verdict":"valid","ruleId":"R1","explanation":"The same link appears three times."}
```

Exactly three fields are required. A `valid` response needs a known rule ID. A `rejected` response needs a null `ruleId`. Explanations must be nonblank and at most 500 characters. Treat them as untrusted display text.

- **Malformed output or provider failure** leaves the report pending. [Inference retries](operations.md#inference-and-recovery) continue independently of broker retries and can incur repeated charges.
- **A well-formed but incorrect verdict** passes validation. A false positive can contribute to a block and a false negative can hide a violation. Subsequent reports under the same configuration reuse the error. No human override exists today.
- **Test coverage** includes [simulated provider responses](../tests/ForumReports.Tests/LlmAssessorTests.cs) and [prompt injection cases](../tests/ForumReports.Tests/PromptInjectionTests.cs). These tests check request boundaries and parsing. Live model accuracy remains unmeasured.
