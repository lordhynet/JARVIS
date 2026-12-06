# ADR 0059: executable grading sandbox for code and SQL answers

- **Status:** Proposed; **owner decision recorded: option A** (6 December 2026). Executable grading stays deferred.
  **Nothing here is authorised to be built, provisioned or paid for.** Section 3 is kept as the agreed design to start from
  if the owner later chooses option B; that would need a new owner decision and review.
- **Date:** 6 December 2026
- **Context documents:** Phase 0 v1.2 supplement §5 (sandbox decision, required acceptance tests), ADR 0055 (deterministic
  labs; SQL and code execution excluded), `DELIVERY_STATUS.md` (blocked gate).

## 1. The decision needed

The Lab can teach and grade capacity, algorithm and data-model work deterministically (ADR 0055), but it can't **run** an
answer: code, SQL queries or runtime simulations. Running untrusted answers needs an isolated runner, and the supplement
rules out the two cheap places:

- **inside Core** (an in-process interpreter or ordinary Core container), and
- **the owner's laptop as the default unattended runner.** Core itself runs on that laptop today (Docker Desktop, 16 GB,
  regularly short of memory), so a runner beside it would share the machine Core and the owner's data live on.

So the choice is between keeping executable grading deferred and paying for a separate, disposable runner.

## 2. Options

| | Option | What the owner gets | Cost and effort | Risk |
|---|---|---|---|---|
| A | **Keep it deferred** (recommended now) | Code and SQL questions with authored reference answers and rubric grading, labelled "not executed". Everything else in the Lab works. | None | No execution feedback; the owner checks their own code. |
| B | **A small dedicated cloud VM as the runner** (recommended when wanted) | Real execution for a fixed list of languages and a synthetic SQL database, results back on the canonical attempt. | A monthly VM charge (to be quoted for the chosen provider and size before any decision), plus build work: runner, protocol, platform tests. | Contained by the design below; the platform tests must pass on the actual VM. |
| C | A local VM on the laptop (Hyper-V or WSL2) | The same, without a cloud bill. | Memory the laptop doesn't have; runs only while the laptop is on. | Shares the host with Core and the owner's data. **Not recommended**; at most a manual, owner-started option assessed separately. |

## 3. Design if the owner chooses B

Reuses existing JARVIS infrastructure; adds one isolated executor, not a new engine, scheduler or history.

- **Flow:** an attempt that needs execution becomes an `AgentRuntime` job under Policy, with a receipt. Core sends the runner
  one bounded job (answer text, test-image version, limits, a one-time job id) over an allowlisted, authenticated channel.
  The runner returns one bounded result. Core writes it to the canonical `TrainingAttempt`; no second history.
- **Runner identity:** its own credential, able only to fetch jobs and post results. No Core secrets, database, volumes,
  Docker socket, host devices or laptop action grants.
- **Isolation per attempt:** a fresh microVM (Firecracker class) or a gVisor-hardened container inside the dedicated VM,
  destroyed after the run. Unprivileged user, restricted system calls, read-only pinned toolchain image, disposable scratch.
- **No network:** denied at the VM and at the sandbox; no metadata service, tailnet or DNS. Toolchains are prebuilt and
  pinned; nothing is downloaded during a run.
- **Limits:** CPU, memory, process count, disk, output size and wall-clock time. Cancellation kills the whole process tree.
  Hitting a limit gives an honest "not completed" result, never a pass or a guessed score.
- **SQL:** a disposable synthetic database per run, restricted privileges, no owner data.
- **Untrusted output:** program output is data, never instructions; it is size-bounded and shown as text. Hidden tests and
  reference solutions never reach a model or the client.
- **Binding:** each run is bound to one attempt (question, rubric and test-image version, assistance flag, epoch,
  cancellation id). A duplicate delivery can't save twice; a late result after cancellation, deletion or revocation is
  dropped; nothing rewrites an existing score.
- **Budget:** execution is not an AI call, but the VM's cost is infrastructure, tracked separately from the AI budget as the
  budget policy requires.
- **Off by default:** behind a Core switch the owner turns on; without it, option A's behaviour stays.

## 4. Acceptance tests (all on the actual chosen platform)

Escape attempts, network and DNS exfiltration, fork bombs, disk and output exhaustion, malicious output, cancellation, crash,
retry, cleanup and residue between runs, duplicate and late results, and the "not completed" result on every limit. CI
keeps fixture tests for the protocol and binding; the platform tests run against the real VM before the switch is turned on.

## 5. Owner decision

6 December 2026, the owner: "a" — **option A, keep executable grading deferred.** Code and SQL questions keep authored
reference answers and rubric grading, labelled "not executed". No runner is built, provisioned or paid for, and the
`DELIVERY_STATUS.md` gate stays blocked. Questions 2 and 3 below apply only if the owner revisits this with option B.

The questions as asked:


1. Keep executable grading deferred (A), or plan for a runner (B)?
2. If B: which cloud provider and region, and what monthly infrastructure spend is acceptable for it?
3. Which languages first? Suggested: Python and SQL (PostgreSQL), then C# if wanted.
