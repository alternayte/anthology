# Anthology — convenience commands

# Backend
build:
    dotnet build Anthology.slnx

run:
    ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Anthology -lp http
test:
    dotnet test Anthology.slnx

seed-catalog *args:
    ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Anthology -- seed-catalog {{args}}

watch:
    ASPNETCORE_ENVIRONMENT=Development dotnet watch run --project src/Anthology --no-launch-profile

# Database
db:
    docker compose up -d

db-down:
    docker compose down

migrate:
    #!/usr/bin/env bash
    cd src/Anthology
    dotnet ef database update --context Anthology.Modules.Identity.IdentityDbContext
    dotnet ef database update --context CatalogDbContext
    dotnet ef database update --context TrackingDbContext
    dotnet ef database update --context ProfileDbContext
    dotnet ef database update --context RecommendationsDbContext
    dotnet ef database update --context NotesDbContext
    echo "All migrations applied. Deedbox applies its own schema when the app starts in Development."

# One-time move of events from the old es schema into Deedbox. Start the app once first, so the deedbox schema exists.
migrate-es:
    docker compose exec -T postgres psql -U anthology -d anthology -v ON_ERROR_STOP=1 < scripts/migrate-es-to-deedbox.sql

add-migration module name:
    #!/usr/bin/env bash
    cd src/Anthology
    case "{{module}}" in
      identity)        dotnet ef migrations add {{name}} --context Anthology.Modules.Identity.IdentityDbContext --output-dir Modules/Identity/Migrations ;;
      catalog)         dotnet ef migrations add {{name}} --context CatalogDbContext --output-dir Modules/Catalog/Migrations ;;
      tracking)        dotnet ef migrations add {{name}} --context TrackingDbContext --output-dir Modules/Tracking/Migrations ;;
      profile)         dotnet ef migrations add {{name}} --context ProfileDbContext --output-dir Modules/Profile/Migrations ;;
      recommendations) dotnet ef migrations add {{name}} --context RecommendationsDbContext --output-dir Modules/Recommendations/Migrations ;;
      notes)           dotnet ef migrations add {{name}} --context NotesDbContext --output-dir Modules/Notes/Migrations ;;
      *) echo "Unknown module '{{module}}'. Use: identity, catalog, tracking, profile, recommendations, notes"; exit 1 ;;
    esac

# Frontend
dev:
    cd src/Anthology/ClientApp && npm run dev

install-ui:
    cd src/Anthology/ClientApp && npm install

generate-api:
    cd src/Anthology/ClientApp && npx @hey-api/openapi-ts

codegen:
    just export-openapi
    just generate-api

# OpenAPI — generates the spec at build time without running the server
export-openapi:
    #!/usr/bin/env bash
    dotnet build src/Anthology/Anthology.csproj
    rm -f src/Anthology/obj/Anthology.OpenApiFiles.cache
    dotnet msbuild src/Anthology/Anthology.csproj -t:GenerateOpenApiDocuments /p:OpenApiGenerateDocuments=true
    mv src/Anthology/Anthology.json src/Anthology/openapi.json
    echo "OpenAPI spec written to src/Anthology/openapi.json"

# Full stack
up: db
    ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Anthology --no-launch-profile
