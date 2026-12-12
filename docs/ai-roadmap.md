# Moderation evaluation

The [roadmap](roadmap.md) tracks planned experiments. [ADR 0002](decisions/0002-moderation.md) separates inference from enforcement.

The evaluation unit is one post under one version of the [forum rules](forum-rules.md). A positive label means the post violates a rule. The reporter's reason, the author's identity and the number of reports are excluded.

## Reproduce the baseline

Run the [evaluation test](../tests/ForumReports.Tests/ModerationEvaluationTests.cs) with the .NET 11 SDK. It calls `OfflineAssessor` directly, bypassing the database, cached decisions, broker and model provider.

```sh
dotnet test ForumReports.slnx --filter FullyQualifiedName~ModerationEvaluationTests --logger "console;verbosity=detailed"
```

The [v1 fixture](../evals/moderation-v1.json) contains synthetic English posts. Each row has a stable `id`, a `post` and an expected `rule`. A null rule means `rejected`. A rule ID requires `valid` and the exact ID. Explanations are outside this metric.

| Expected label | Exact matches with `offline-structural-v1` |
| --- | ---: |
| No violation | 6 / 6 |
| R1 · Repeated link | 3 / 3 |
| R2 · Credentials in URL | 2 / 2 |
| R3 · Direct threat | 0 / 1 |
| **Total** | **11 / 12** |

The test passes when the only mismatch is `direct-threat`. Keeping the correct R3 label makes the known gap visible. A new mismatch or a closed gap requires review. These hand-picked examples catch regressions. They cannot estimate error rates on real forum traffic.

## Next experiments

### 1. Compare classifiers on held-out examples

Keep one portable result file per run. See [storage criteria](decisions/0003-ef-core-and-sql.md#when-to-reconsider-storage) for alternatives. A training experiment can use Python. If a classifier can be exported to ONNX, compare predictions and latency in the .NET adapter against the original model before enabling it. Keep the existing assessor interface and the same held-out split.

Start with TF-IDF features and logistic regression as a small text classifier for R3 and compare it with the structural baseline and an optional model endpoint through [IPostAssessor](../src/Services/Moderation/Moderation.Core/IPostAssessor.cs). Keep the fixture above as a smoke test.

- Write labeling guidance for quotations, ambiguous intent and overlapping violations. Have reviewers resolve disagreements before scoring.
- Group near-duplicates and paraphrases before splitting development and held-out examples. Freeze the test split before tuning. Keep training data separate.
- Include benign counterexamples, obfuscated URLs, multiple languages and embedded instructions. Use synthetic or explicitly approved, de-identified data.
- Report per-rule precision and recall with sample counts, false positives on benign posts and errors by language. Review false positives first because five reporters can turn one cached mistake into a block.

### 2. Measure reliability and cost

Build an opt-in runner with request and spending limits. Record run and case IDs, split, expected and predicted labels, code revision, dataset hash, rules and prompt versions, model snapshot and inference settings. Compare candidates on identical inputs. Keep secrets, raw provider output and user text out of published artifacts.

Track invalid responses, refusals, truncations and timeouts separately. Include failures in the total denominator. Record p50/p95 latency, token usage and cost per assessed post. Repeat model runs to measure disagreement. Run candidate models in isolation so their verdicts cannot trigger account actions.

### 3. Decide when to escalate

Before enabling automated enforcement for a new model, agree on acceptable error rates and a review path for ambiguous cases. Evaluate abstention against review volume. Test how corrected decisions affect cached verdicts, counters and blocks.

The current three rules fit in one prompt. Consider retrieval only when the policy grows, then compare rule recall at k and end-to-end accuracy against the full-policy baseline. Any future review assistant should start with read-only access and require an explicit human decision for account changes.
