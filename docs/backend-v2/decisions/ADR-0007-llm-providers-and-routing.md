# ADR-0007 — Adaptateurs fournisseurs LLM, routage et tarification versionnée

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 3

## Contexte

Les services actuels (`Chat`, `Cours`, `Quiz`, `GPOE26.ApiService`) appellent `GPOE26.ServiceDefaults.Llm.LlmClient` directement sans passerelle centrale, sans adaptateur Anthropic et sans tarification versionnée.

## Décision

1. **Deux familles d'adaptateurs au MVP** (un adaptateur par protocole, jamais un projet par marque) :
   - `OpenAiCompatibleProviderAdapter` : OpenAI, OpenRouter, Ollama/local.
   - `AnthropicProviderAdapter` : API Messages Anthropic (`x-api-key`, `anthropic-version`).
2. **Confidentialité API** : utilisation d'offres API sans entraînement sur les données client ; aucun identifiant direct utilisateur dans les prompts système ; aucun contenu de prompt dans `ModelRequests`, `ModelUsage` ou les événements Outbox.
3. **Mesure exacte et tarifs versionnés** :
   - `ProviderPricing` est versionné par fenêtre temporelle (`EffectiveFrom` / `EffectiveTo`, `Version`, `Currency`).
   - Si un fournisseur ne renvoie pas le décompte de tokens, les champs restent **`null`** avec `MeasurementSource = Unavailable` — **jamais de tokens inventés**.
4. **Migration progressive** : `GatewayLlmService` derrière `ILlmService` (et passerelle `IModelGatewayClient` pour les services), pilotée par `FeatureFlags:ModelsGateway`.

## Conséquences

- Les coûts sont reproductibles et rapprochables avec les relevés fournisseurs (< 1 % d'écart).
- L'ajout ultérieur de Google Gemini consiste à ajouter un adaptateur dans `GPOE26.Models/Providers/` sans nouveau projet.
