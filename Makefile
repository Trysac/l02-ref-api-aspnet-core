# Aforo API in C# / ASP.NET Core (l02-ref-api-aspnet-core). Every validation target runs
# scripts/run_ci.py, which appends one devlog.v1 line to devlog/ci.jsonl. Without `make`, run the
# same commands with python directly (README). Ports: 20280 test mode, 20281 non-test probe.
SHELL := /bin/sh
.DEFAULT_GOAL := help
PY ?= python
SPEC_TAG ?= v2.0.0
SPEC_REPO ?= $(if $(wildcard ../r1-aforo-spec/.git),../r1-aforo-spec,https://github.com/Trysac/r1-aforo-spec.git)
TARGET ?= http://127.0.0.1:20280

.PHONY: help setup spec spec-sync build up run seed test test-sqlserver mutation ci e2e conformance eval load bench measure policies report

help: ## List targets
	@grep -hE '^[a-z-]+:.*?## ' $(MAKEFILE_LIST) | awk 'BEGIN{FS=":.*?## "}{printf "  %-10s %s\n", $$1, $$2}'

setup: spec ## Pin the spec, install the suite, restore local tools, enable the pre-push hook
	dotnet tool restore
	git config core.hooksPath .githooks

spec: ## Clone r1-aforo-spec at SPEC_TAG into .aforo-spec (read only) and install the suite
	@if [ ! -d .aforo-spec ]; then git clone --depth 1 --branch $(SPEC_TAG) $(SPEC_REPO) .aforo-spec; fi
	cd .aforo-spec && uv sync --frozen && npm ci --no-audit --no-fund && uv run --frozen python scripts/install_hurl.py

spec-sync: ## Copy the contract files from the pinned spec into src/Aforo.Api/Contract
	cp .aforo-spec/contract/openapi.yaml .aforo-spec/contract/problems.yaml .aforo-spec/contract/seed/seed-v1.json src/Aforo.Api/Contract/

build: ## Publish bin/aforo and the migrations bundle bin/efbundle
	$(PY) scripts/run_ci.py build --no-log

up run: build ## Run locally in test mode on 20280 (SQLite; compose.yaml with SQL Server is the docker phase)
	AFORO_TEST_MODE=true AFORO_PORT=20280 AFORO_CLOCK_FIXED=2027-03-01T12:00:00Z ./bin/aforo/aforo

seed: ## Reset a running test-mode instance to the seed
	curl -fsS -X POST $(TARGET)/__test__/reset

test: ## Unit and integration tests with the 85 % coverage gate
	$(PY) scripts/dotnet_test.py

test-sqlserver: ## Integration suite on SQL Server 2022 via Testcontainers.MsSql (docker phase D1; needs Docker)
	docker build -q -t aforo-l02-mssql:2022-cu28-gdr1-patched docker/mssql
	AFORO_IT_SQLSERVER=1 TESTCONTAINERS_RYUK_DISABLED=true dotnet test --project tests/Aforo.IntegrationTests -c Release

mutation: ## Stryker.NET on the domain (break at 70 %)
	$(PY) scripts/checks.py mutation

policies: build ## Regenerate docs/endpoint-policies.md (u709)
	./bin/aforo/aforo policies > docs/endpoint-policies.md

ci: ## Full local validation (logs to devlog/ci.jsonl)
	$(PY) scripts/run_ci.py ci

e2e conformance: ## Full conformance profile (300 clients, 500 examples per operation, Newman)
	$(PY) scripts/run_ci.py e2e

eval: ## Acceptance layer only
	$(PY) scripts/run_ci.py eval

load: ## Race layer only
	$(PY) scripts/run_ci.py load

bench: build ## The stampede: 300 clients on one 50-seat event, then spread over 300 events
	$(PY) scripts/measure_race.py
	$(PY) scripts/measure_race.py --events 300 --capacity 2 --out race-spread.json

measure: ## JIT vs ReadyToRun vs trimmed vs Native AOT (ADR 0003)
	$(PY) scripts/measure_startup.py

report: ## Regenerate docs/development-report.md from devlog/
	$(PY) scripts/devlog_report.py
