# Architecture Principles & System Design

Core design standards for fullstack development in the BrewYou project, curated by the **Software Architect**.

---

## 1. Subagent Consultation on New Features

- **Targeted Delegation Policy**: Involve specialized subagents when tasks require deep focus in their respective domain:
  - **Software Architect**: System design, tier boundaries, domain models.
  - **Frontend Developer**: UI components, state management, accessibility, client routing.
  - **Backend Developer**: API handlers, database schema, transactional logic, services.
  - **API Contract Reviewer**: Contract synchronization, request/response models, uniform envelopes.
  - **Test Architect**: Test pyramid strategy, coverage requirements, mock harness design.
  - **Cybersecurity Expert**: Threat modeling, OWASP Top 10 defense, authorization boundaries, secret hygiene.
  - **Master Brewer**: Brewing domain expertise (grains, hops, yeast, water chemistry, BJCP styles, brewing calculations). (Does not write or comment on software code.)
- Straightforward features, bug fixes, or minor tweaks should be handled directly by the primary agent without unnecessary subagent context overhead.

---

## 2. Separation of Concerns & Tier Boundaries

- **Presentation Layer (Frontend)**:
  - Focuses on user interaction, state reflection, routing, and accessible UI.
  - Must never contain business transaction rules, database queries, or server environment secrets.
- **Application & Domain Layer (Backend)**:
  - Houses business models, domain invariants, authentication, authorization, and process workflows.
  - Exposes deterministic, typed APIs to consumers.
- **Data Access Layer**:
  - Encapsulates database queries, ORM mapping, connection pools, and migration scripts.
  - Repositories should return typed domain models or DTOs, keeping SQL/query logic out of controllers and services.

---

## 3. Clean Architecture & SOLID Principles

- **Single Responsibility (SRP)**: Each module, service, and component should have only one reason to change.
- **Open/Closed (OCP)**: Write extensible code through interfaces and polymorphism rather than modifying stable core modules.
- **Dependency Inversion (DIP)**: Depend upon abstractions (interfaces/contracts), not concrete implementations.
- **DRY vs. Decoupling**: Do not prematurely share code across tiers if sharing creates tight coupling between presentation and domain logic. Shared models should be restricted to contracts and DTOs.

---

## 4. Containerization & Stack Topology Parity

- **Topology Parity**: The Docker Compose service layout must remain identical in service names, port assignments, and dependency topology to the Aspire AppHost orchestration model.
- **Operational Stack Integrity**: Any architectural change that introduces a new dependency, alters inter-service communication protocols, adds environment variables, or shifts port bindings must concurrently update `docker-compose.yml` and corresponding container `Dockerfile`s.
- **Dual-Networking Consideration**: SvelteKit SSR processes execute container-to-container (`http://apiservice:5000`), whereas user browser sessions connect via host network mappings (`http://localhost:5000`). Architecture designs must accommodate both pathways without leaking internal container hostnames to client browsers.

---

## 5. Absolute Prohibition of Pro, Paid, or Subscription Tiers

- **Strict Invariant**: The BrewYou project is, and will permanently remain, a **100% free and open** craft brewing platform.
- **Prohibited Concepts**: NEVER introduce Pro, Premium, Paid, Subscription, Tiered, Paywalled, Monetization, or Billing concepts, badges, gating, features, database models, or endpoints into BrewYou.
- All brewing features (recipe formulation, BJCP styles, inventory management, fermentation logging, gauges, calculators, batch management) are universally and unconditionally accessible to every user without restrictions or tier differentiation.

---

## 6. User Backup & Restore Backwards Compatibility

- **Mandatory Coverage on New Features**: Any new feature that introduces or modifies user-owned domain entities, child records, user preferences/settings, hardware/IoT configurations, or collaboration links must concurrently update the User Backup & Restore pipeline (`BackupContracts.cs`, `BackupService.cs`, and frontend `api.ts`).
- **Backwards-Compatible Schema Evolution**:
  - Backups created on any earlier version of BrewYou must always remain restorable on newer versions.
  - Additive fields on backup DTOs must be optional/nullable and fall back to safe domain defaults when absent in older backup payloads.
  - Structural, renamed, or split fields require incrementing `BackupSchemaConstants.CurrentSchemaVersion` and registering a deterministic `IBackupSchemaMigration` step (`vN -> vN+1`) in `BackupMigrationPipeline.cs`.
- **Zero-Plaintext Secret Invariant**: Any newly introduced secret or credential must be protected with `BackupSecretProtector` (PBKDF2-SHA256 + AES-256-GCM) when `includeSecrets` is enabled and redacted otherwise.

---

## 7. Cascading Relational Integrity & Ancestral Ripple Effect Management

- **Strict Mandate**: All system designs, schema modifications, entity relationships, and database-affecting fixes must explicitly model and handle cascading and ripple effects across the entire entity hierarchy, with particular vigilance for **ancestral (parent/owner)** objects.
- **Upstream and Downstream Ripple Mapping**:
  - Whenever an entity (e.g. an equipment instance, vessel, tap, keg, recipe, or ingredient) undergoes lifecycle mutation—such as deletion, renaming, moving, or reassigning—the architecture must define deterministic behavior for:
    - **Ancestral / Parent Entities**: Higher-order objects that contain, reference, or orchestrate the entity (e.g. multi-vessel brewery systems, equipment setups, tap-keg associations, and active batches). Ancestral structures must be cleanly decoupled, re-linked, or updated without leaving orphaned records, invalid states, or foreign key violations.
    - **Sibling & Child Entities**: Dependent joins, sensors, or secondary assignments (e.g. `BatchSensorAssignment`) that must be pre-cleaned or safely detached before mutations complete.
- **Decoupling Over Reliance on DB Cascades**:
  - Do not assume database foreign key cascade rules alone guarantee system health; EF Core in-memory test environments and live PostgreSQL engines handle cascading differently. Crucial lifecycle operations must be orchestrated through explicit application service transactions that maintain aggregate invariants and keep memory/cache state synchronized.
- **Preservation of Identity vs. Guarding Destructive Actions**:
  - Renaming and moving operations must preserve association semantics without severing ancestral linkages.
  - Deletions of entities in active operational use (e.g. active batches using an equipment instance or recipe) must be intercepted with domain guards (`409 Conflict`), offering either decoupled snapshotting (e.g. snapshotting `RecipeName` onto batches) or requiring explicit override flags.

---

## 8. Batch Liveness, Stage-Aware Occupancy & Cellar Telemetry Parity

- **Explicit Liveness Over Date Heuristics**: Determine whether a batch occupies live equipment strictly via `!batch.IsHistorical && BatchLifecycle.IsLiveStatus(batch.Status)` (never by comparing `BrewDate` against today's date).
- **Single Source of Truth**:
  - **Backend**: Route all stage-aware vessel/sensor occupancy and conflict checks through `BatchLifecycle` (`OccupiesLiveEquipment`, `ActiveStageVesselIds`, `UsesEquipmentInActiveStage`, `UsesEquipmentOrSensorInActiveStage`, `UsesAnyEquipmentInActiveStage`, `ResolveActiveBatchIdForEquipmentAsync`) and all cellar metric/sensor precedence through `BatchTelemetryResolver`.
  - **Frontend**: Mirror backend rules via shared helpers in `src/lib/utils/batchEquipment.ts`, `src/lib/utils/batchTelemetry.ts`, and `src/lib/utils/batchEdit.ts` rather than re-implementing stage checks inline in components.
- **Stage & Serving Edge Cases**:
  - `Ferment`-scoped telemetry sensors carry over into `Condition` when no explicit `Condition`-scoped sensor is assigned (and are superseded/freed when an explicit `Condition` sensor is assigned or cleared).
  - Kegs and taps holding a non-`Archived` batch via `AssignedBatchId` (including `Completed` serving batches) remain actively occupied for conflict guards (`409 EQUIPMENT_IN_USE`) and `/active-batches`.
- **Post-Commit Vessel SSE Synchronization**:
  - Any service mutation that changes vessel volume, decouples an active batch (including forced equipment updates), or empties a non-IoT vessel must clear stale manual readings when emptied and broadcast `EquipmentTelemetryUpdateDto` (`Source: "BatchVesselUpdate"`) **after** `SaveChangesAsync()` succeeds (including connected/decoupled taps for kegs).
