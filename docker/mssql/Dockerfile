# Development SQL Server for compose and Testcontainers (ADR 0009, amendment 2026-12-22).
# The official image, pinned by digest, with only its own Ubuntu packages upgraded from the Ubuntu
# archive (jammy-updates): nothing from third parties, and Microsoft's own repository is left out
# so the SQL Server and tools packages stay exactly as Microsoft shipped them in this tag.
FROM mcr.microsoft.com/mssql/server:2022-CU28-GDR1-ubuntu-22.04@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff
USER root
RUN apt-get -o Dir::Etc::sourceparts=/nonexistent update \
 && DEBIAN_FRONTEND=noninteractive apt-get -o Dir::Etc::sourceparts=/nonexistent upgrade -y --no-install-recommends \
 && apt-get clean && rm -rf /var/lib/apt/lists/*
USER mssql
# Same probe as compose (Trivy DS-0026); the password comes from the container's environment.
HEALTHCHECK --interval=5s --timeout=5s --start-period=20s --retries=30 \
  CMD /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -Q "SELECT 1" -b -o /dev/null || exit 1
