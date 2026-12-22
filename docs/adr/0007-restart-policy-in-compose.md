# ADR-0007: `restart: unless-stopped` for the API and SQL Server in the production-like compose

- Status: accepted (revisable-por-miguel)
- Date: 2026-12-21
- Deciders: principal engineer (agent); Miguel reviews

## Context and problem statement

During the D6 max-RPS search the API process died once (E024: exit 139, fail-fast inside
SqlClient `BuildParamList`) and, with no restart policy in `compose.yaml`, it stayed down until
someone ran `docker compose up` again. Any process can die (a runtime or driver bug, a host
hiccup); a production-like stack should come back on its own.

## Decision drivers

- Availability of the production-like stack without an operator.
- Keeping crashes visible: a restart must not hide them.

## Considered options

1. No restart policy (status quo): a crash is a full outage until someone acts.
2. `restart: unless-stopped` on `api` and `sqlserver` in `compose.yaml`.
3. `restart: on-failure:N`: stops retrying after N crashes, then the outage is silent anyway.

## Decision

Option 2, on both services. It is resilience, not a fix: it does not explain or remove a crash,
so E024 keeps its own record. The crash stays visible in `docker inspect` (`RestartCount`), in
`docker compose ps` and in the logs of the previous instance (`docker logs` keeps them).
`compose.test.yaml` inherits the policy; benches and reproductions that must see a crash check
`RestartCount` instead of `Running`.

## Consequences

- Good: a crashed API is back after its start time (about 3 s ready with ReadyToRun, D6), and
  `depends_on: service_healthy` still orders the first start.
- Bad: a crash loop restarts forever; watch `RestartCount` (an alert on it is part of any real
  deployment, not of this stack).

## Validation

`docker compose config` shows `restart: unless-stopped` on both services; E024 reproductions read
`RestartCount`.
