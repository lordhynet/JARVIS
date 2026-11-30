# ADR 0042: personal Lab access is an owner-granted device capability

Status: proposed (Engineering Lab Phase 0; closes review finding EL1). Date: 30 November 2026.

## Context
`JarvisItemAuthenticationHandler` maps a device credential to `jarvis_actor = companion`, and the owner browser to `owner`. Learning and Forge endpoints require `CoreOwner`, so a paired companion can't reach them. The Android `CompanionRoutes` allowlist has no notebook surface. A UI mode switch can't change either fact. Making every companion an owner, carrying owner management credentials into the app, or trusting a body-supplied owner ID would all widen access improperly.

## Decision
1. **A new built-in device capability, `jarvis.lab.personal` version 1**, in `IDeviceCapabilityCatalog`:
   - risk **Sensitive**, because notebooks are personal content;
   - not pre-approvable;
   - not allowed while locked;
   - grantable only to a **verified** `AndroidCompanion` device through the existing owner step-up `device.grants` (`DeviceGrantService.GrantAsync`).
2. **A new policy, `CorePolicies.LabDevice`.** It succeeds for:
   - the owner principal; or
   - a companion principal whose `jarvis_device_id` holds an **active, unrevoked** `jarvis.lab.personal@1` grant **for the current credential fingerprint**, where the device is verified and not locked out. A rotated or revoked credential fails.
   - The check runs per request against current grant state, never a cached claim.
3. **Owner derivation:** every Lab resource carries the single owner scope, **derived by Core** in the same way as `ForgeProgrammePolicy.OwnerScope`. Request bodies carry no owner or device IDs that Core trusts. Resource lookups always filter by owner scope, so IDs can't cross ownership.
4. **Lab endpoints accept only `LabDevice`.**
   - They never grant learning, Forge, device, grant, privacy or budget management. Those stay `CoreOwner` and owner step-up.
   - Lab read models expose only notebook, challenge and progress views prepared for the Lab, not the owner's raw learning store.
5. **The mode switch isn't enforcement.** A Lab-granted device may call Lab endpoints whichever mode its UI shows. Revoking the grant is the off switch, and audio-only companion paths need no Lab grant.
6. **Privacy epoch:** Lab requests carry the privacy epoch the app bound (`PrivacyBoundary`). Core refuses on mismatch, and the app invalidates its local Lab state (ADR 0043).

## Endpoint matrix (Phase 1 subset, illustrative names under the existing API conventions)
| Endpoint | Owner | Lab-granted device | Paired device without grant | Wrong, revoked or rotated |
|---|---|---|---|---|
| `GET /api/lab/v1/notebooks` | allow | allow | 403 | 401 or 403 |
| `PUT /api/lab/v1/notebooks/{id}/canvas` | allow | allow (own owner scope) | 403 | 401 or 403 |
| existing `/api/learning`, `/api/forge` | allow | **403** (unchanged) | 403 | 401 or 403 |
| device, grant, privacy and budget management | step-up | **403** | 403 | 401 or 403 |
| existing companion voice routes | allow | allow (unchanged) | allow (unchanged) | 401 or 403 |

## Required tests (the first Core Lab slice, before any data route)
A paired but unentitled device, an entitled device, a wrong device ID, revoked and rotated credentials, a stale privacy epoch, a cross-owner resource ID, management routes still denied, and companion voice routes unchanged. An architecture test asserts every `/api/lab` route requires `LabDevice` and that no pilot route exists (LAB-15).

## Consequences
No new login service and no owner credential on the device. Granting Lab access is an explicit owner action through the existing step-up path. This changes no live credentials until the owner grants the capability.
