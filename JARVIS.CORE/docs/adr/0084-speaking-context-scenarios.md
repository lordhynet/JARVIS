# ADR 0084: practice conversations for the speaking contexts that have none

Status: **proposed** (17 December 2026). This design needs review before the slice merges, and the slice needs its own exact-source
review.

## Context

Requirement §4.1 says the communication coach is "not an interview-only feature" and names nine contexts. What exists today:

| §4.1 context | Authored practice today |
|---|---|
| Interviews | 16 interview-area prompts, and a scenario for each interview mode (ADR 0011, ADR 0070) |
| Recruiter calls | `scenario-recruiter`, `recruiter` |
| Presentations | `scenario-presentation` |
| Everyday workplace communication | `workplace-update`, `point-first`, `recovery`, `scenario-rapid-communication` (ADR 0076) |
| Social conversations | `small-talk`, one prompt with nobody to respond to |
| **Technical meetings** | none |
| **Networking** | none |
| **Dating and social situations** | none beyond `small-talk` |
| **Phone calls** | none beyond the interview phone screen |

`CoachingScenarios` already runs a fixed set of questions as one conversation, in text and voice, with a free checklist debrief and
measured delivery. So the gap is authored content.

**One limit is in the way.** The voice tool `core_coaching_catalog` returns every exercise, and a voice tool result may be at most
6,000 bytes (`CoreVoiceTools.MaxOutputBytes`). With 38 exercises, the result is already close to that limit. Over it, the tool
returns a "context exceeds" note instead of the list, so the voice coach could not offer any exercise. Adding content therefore has
to come with a smaller result.

## Decision

1. **Four new scenarios** in `CoachingScenarios.All`, area `Communication`, three turns each. Keys are stable once shipped.

   | Key | Title | Persona (id, name, style) | Seconds | Pace guide | Rubric |
   |---|---|---|---|---|---|
   | `scenario-technical-meeting` | Technical meeting | `lead`, Tech lead, Brief and practical; `engineer`, Backend engineer, Questions assumptions | 60 | `technical` | Communication |
   | `scenario-phone-call` | Phone call | `contact`, Person on the phone, Helpful but can only hear you | 45 | `social` | Communication |
   | `scenario-networking` | Networking event | `attendee`, Fellow attendee, Curious and friendly | 45 | `social` | Conversation |
   | `scenario-social` | Social conversation | `acquaintance`, New acquaintance, Relaxed and wants a two-way conversation | 45 | `social` | Conversation |

   The turns (question, then pressure label):
   - **Technical meeting**
     1. lead: "Give your update on one piece of work: where it stands, the main risk and what you need from this group." Point first
     2. engineer: "I don't follow why you chose that approach. Explain it again in shorter sentences." Explain again calmly
     3. lead: "We are running over. Sum up the decision, who owns it and the next step." Clear close
   - **Phone call**
     1. "Thanks for calling. Who am I speaking to, and what do you need today?" Clear opening
     2. "Sorry, the line broke up. Say the key detail again, slowly. A made-up detail is fine." Repeat slowly
     3. "Before we finish, tell me what you understand will happen next." Confirm and close
   - **Networking event**
     1. "Hi, I don't think we have met. What do you do?" Short introduction
     2. "I have just moved from operations into product work, and it has been a big change. Respond to that, then ask me one question
        about it." Listen and ask
     3. "I need to find a colleague before the next talk. Finish the conversation and suggest one way to stay in touch." Warm close
   - **Social conversation**
     1. "What do you enjoy when you are not working?" Share something specific
     2. "I have been learning to cook, and last weekend it went badly wrong. Respond to that, then ask me one question about it."
        Listen and ask
     3. "I have enjoyed talking to you. How would you like to leave things?" Comfortable close

2. **A conversation rubric** for networking and social. The communication rubric asks for a reason and an example, which is the wrong
   habit in small talk ("natural, not over-rehearsed", §4.4). The checklist is still whole-word marker coverage found by `Score`, with
   the existing "not an independent competence grade" label:
   - *Share* ("Share one specific thing."): "I enjoy", "I like", "I work", "recently"
   - *Listen* ("Pick up what the other person said."): "you said", "you mentioned", "sounds", "that must"
   - *Ask* ("Ask one question back."): "what was", "how did", "how do you", "do you"
   - *Close* ("End warmly and clearly."): "good to meet", "nice talking", "keep in touch", "let's"
3. **One social scenario covers dating and other social situations.** The wording fits a date, a friend of a friend or a neighbour.
   JARVIS doesn't ask which it is, and doesn't infer or store anything about the owner's relationships beyond the answers themselves.
4. **Three new VOICE skills** (ADR 0079), so this practice shows on the skill map. Existing skills and their exercises don't change.

   | Key | Title | Exercises | Prerequisites |
   |---|---|---|---|
   | `voice.meetings` | Technical meetings | `scenario-technical-meeting` (3 turns) | `voice.structure` |
   | `voice.calls` | Phone calls | `scenario-phone-call` (3 turns) | `voice.structure` |
   | `voice.social` | Networking and social conversation | `scenario-networking`, `scenario-social` (6 turns) | `voice.conversation` |

5. **A smaller `core_coaching_catalog` result.** It lists the same exercises, grouped as `communication` and `interview`, each with
   `id`, `title` and `targetSeconds`. `requiresStory` and `requiresClaim` appear only when true. The exercise version is dropped: no
   voice tool accepts one, and Core pins the current version when an exercise starts. The HTTP catalogue does not change.
6. **No new state, endpoint, migration, dependency, model call or cost.** The domain registry adds a template entry for each new
   scenario on its own, as it did for ADR 0070 and ADR 0076.

## Gaps left alone

- **Negotiation** is an open owner question (ADR 0079). Nothing here adds it.
- The prompts are fixed, so the other person's lines do not react to the answer. Adaptive conversation would need a model and its own
  design.

## Rollback

An older build doesn't know the new exercise ids. If any of these conversations have been practised, the older build's coaching list
for that session fails with "Coaching exercise not found", because each summary looks up its exercise title. Delete those attempts
before rolling back, or roll forward instead. ADR 0070 and ADR 0076 have the same limit.

## Checks the slice must carry

- The four scenarios exist with the area, seconds, turns and pace guide above, and every turn's persona exists.
- Every earlier scenario keeps its area, seconds and coach role. The new ones use the communication coach.
- Every conversation-rubric marker is found by `Score` in an answer that uses it.
- Each new scenario runs through the voice flow with no model call, one question per answer, to a debrief with its own rubric.
- The three skills validate and list every turn, and the six earlier VOICE skills are unchanged.
- The voice catalogue lists **every** exercise exactly once, keeps the story and claim flags, and leaves at least 1,000 bytes free.
- No question states a digit.

## Slice

1. The scenarios, rubric, pace mapping, skills, the smaller voice catalogue, tests and docs.

## Rejected

- **More single prompts** like `small-talk`: the missing practice is responding to another person, which needs turns.
- **A separate dating scenario:** it adds a sensitive label to stored history with no different practice.
- **Raising the voice output limit:** it bounds what each tool call adds to a paid realtime session.
