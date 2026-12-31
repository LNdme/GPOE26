# Guide de développement local — Backend V2

## 1. Prérequis

- **.NET SDK 10.0.x** (vérifié avec `10.0.115`)
- **Docker** (pour PostgreSQL via Aspire, `User.Tests` / Testcontainers, et sandboxes MCP/Python)
- **PostgreSQL 16 ou 18** (fourni automatiquement par Aspire `GPOE26.AppHost`)

## 2. Commandes essentielles (.NET 10 / Microsoft.Testing.Platform)

```bash
# Restaurer et compiler toute la solution
dotnet restore GPOE26.slnx
dotnet build GPOE26.slnx --no-restore

# Exécuter les tests rapides (unitaires, logique, architecture, User/Quiz)
dotnet test --solution GPOE26.slnx --no-build --no-restore --filter "Category!=Integration"

# Exécuter uniquement les tests d'architecture
dotnet test --project GPOE26.Architecture.Tests/GPOE26.Architecture.Tests.csproj

# Exécuter les tests PostgreSQL de GPOE26.Tests (ex. UserWorkspaceSchemaTests)
GPOE26_USER_TEST_CONNECTION_STRING="Host=127.0.0.1;Port=5432;Database=gpoe26_test;Username=gpoe26;Password=gpoe26_test" \
  dotnet test --project GPOE26.Tests/GPOE26.Tests.csproj --filter "Category!=Integration"

# Audit de vulnérabilités NuGet (directes + transitives)
dotnet list GPOE26.slnx package --vulnerable --include-transitive
```

> **Note importante** : `global.json` active `Microsoft.Testing.Platform`. Utilisez toujours `--solution GPOE26.slnx` ou `--project <chemin>` avec `dotnet test`.

## 3. Lancement local via .NET Aspire

```bash
# Optionnel : configurer une clé LLM locale ou OpenRouter via user-secrets
dotnet user-secrets set "Parameters:llm-apikey" "<votre_cle>" --project GPOE26.AppHost

# Démarrer tous les services + PostgreSQL + tableau de bord OTel Aspire
dotnet run --project GPOE26.AppHost
```

## 4. Feature Flags V2 en local

Dans `appsettings.Development.json` ou les variables d'environnement (ex. `FeatureFlags__ActivityOutbox=true`) :

| Clé | Défaut | Effet |
|---|---|---|
| `FeatureFlags:ActivityOutbox` | `true` | Active l'écriture et le dispatch des événements Outbox (`user.registered.v1`, `user.logged_in.v1`, …) |
| `FeatureFlags:IdentityV2` | `false` | Active les routes `/api/v1/auth/*` (Phase 2) |
| `FeatureFlags:ModelsGateway` | `false` | Bascule les appels LLM vers `GPOE26.Models` (Phase 3) |
| `FeatureFlags:AgentsCloudExecution` | `false` | Bascule les agents vers `GPOE26.Agent.Execution` (Phase 4) |

Pour désactiver instantanément un flux V2 en cas d'incident (rollback), passer le drapeau correspondant à `false` et redémarrer le service.
