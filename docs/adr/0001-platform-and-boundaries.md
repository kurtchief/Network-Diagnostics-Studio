# ADR 0001: Platform and module boundaries

- Status: accepted
- Date: 2026-12-10

## Decision

Use .NET 10 LTS with platform-neutral class libraries for probes, storage contracts, diagnostics, and integrations, and a Windows-only WPF desktop. Use SQLite as the local store and avoid mandatory device or cloud dependencies. A small deterministic executable test harness keeps the core testable on Windows and Linux without requiring test-runner packages.

## Consequences

The desktop may use Windows APIs while probe scheduling and incident analysis remain cross-platform. Vendor adapters require explicit capability checks. The solution uses a pinned SQLite package and CI must report platform-specific build limitations instead of silently skipping them.
