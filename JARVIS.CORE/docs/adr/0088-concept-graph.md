# ADR 0088: a concept graph over the content that already exists

Status: **proposed** (17 December 2026). This design needs review before any code, and each slice needs its own exact-source review. It
builds on ADR 0087, which is also still proposed.

## Context

- The Engineering Lab addendum (v1.2 §20) says: "Knowledge graph connects concepts, prerequisites and mistakes." V12-13 requires it to
  "preserve owner scope and revision history". The 7 December audit lists it as missing, with no design.
- The parts of a graph already exist, but nothing joins them:

| Existing content | Link it already carries |
|---|---|
| Forge TECH skills (ADR 0064) | Authored prerequisites, and pinned question versions |
| Worked explanations (ADR 0060) | A concept key, and hand-chosen links to pinned question versions |
| Questions to revisit (ADR 0082) | The skill and question they came from |
| Lab exercises and open mistakes (ADRs 0055 and 0087) | The exercise only; nothing links it to a skill |

- So an owner who keeps missing "Two transactions, one deadlock" can't see that a worked explanation covers it, or that the
  prerequisite skill, SQL performance, is weak too.

## Decision (proposed)

1. **The graph is a read model, with no graph database, table or stored edge.** It is built on request from the code-authored catalogues
   and the owner's canonical attempts. There is no model call, cost or migration.

2. **Nodes** are the TECH skills, the worked explanations and the Lab exercises, each with its existing key and version. A question is
   not a node; it is the authored evidence that joins a skill to an explanation.

3. **Edges are authored or derived exactly, never inferred from wording:**

   | Edge | Source |
   |---|---|
   | skill **needs** skill | The existing prerequisites |
   | explanation **helps with** skill | Derived: both reference the same question id **and** version |
   | Lab exercise **practises** skill | A new authored list in code, pinned to the exercise version |

   "Helps with" is deliberate: the idempotency lesson reaches Payments through one question, and doesn't teach Payments. All nine current
   explanations reach at least one skill this way.

   The proposed Lab list, all at version 1. An exercise with no fitting skill is listed with none, rather than forced into one:

   | Lab exercise | Skill |
   |---|---|
   | `capacity-orders`, `capacity-events` | `tech.system-design-basics` |
   | `insertion-sort-three`, `binary-search-nine` | `tech.algorithms` |
   | `order-lines-model` | None: no current skill covers table design and normalisation |

4. **Mistakes are attached, not copied.** A skill shows its existing questions to revisit, and the open Lab criteria of the exercises that
   practise it. Both come from their own read models, so a deletion, correction or new version changes the graph at once.

5. **"Start here".** For a skill with something to put right, the graph names its direct prerequisites that also have something to put
   right. It looks one step back only, and it says "also needs work", never "this is the cause": the evidence can't show a cause.

6. **Scope and access.** It is the owner's own evidence, so the route is `GET /api/forge/concepts` under the owner policy, available only
   when Forge is. A phone with Lab access gets nothing new. Private interview sessions, deleted attempts and open exam exercises stay
   excluded by the read models it uses.

7. **No effect on scores or plans.** It doesn't change the skill map, learning cards, Lab grades or the day allocator.

## Checks the slices must carry

- Every edge resolves to an existing key and version, and the prerequisite edges have no cycle.
- Every current worked explanation reaches at least one skill, or is named in the test as having none.
- Every current Lab exercise version is in the authored list, including any listed with no skill, so a new version fails the test until
  someone decides.
- A missed question and a missed Lab criterion each appear on the right skill, and leave when answered well or deleted.
- "Start here" names only direct prerequisites with their own open items, and is empty otherwise.
- An open exam exercise contributes nothing. Private interview answers never appear.
- No answer, reference, prediction or solution text is in the response.
- The route is refused without the owner credential, to a Lab-granted phone, and when Forge is off.

## Slices

1. Core: the authored Lab list, the read model and the route, with tests.
2. Browser: on each skill in the existing skill map, the explanations that help with it, the Lab exercises that practise it, and "Start here".

## Not included

- **A drawn graph.** A list beside each skill answers the question. A picture can follow if the list proves useful.
- **VOICE and CAREER skills.** They use coaching and application evidence, and no explanation or Lab exercise covers them yet.
- **The owner's notes and imported sources.** Linking them would need their consent and deletion rules, and its own design.

## Rejected

- **A graph database or edge table:** the authored content is small and already versioned in code.
- **Finding links with a model or text similarity:** a wrong link would send the owner to the wrong lesson with false confidence.
