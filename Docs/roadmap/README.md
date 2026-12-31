# RekordBot — refonte homelab

Statut : plan de référence ; aucune phase d'implémentation n'est déclarée terminée par ce document. Ne pas confondre fonctionnalités signalées par l'utilisateur, code observé et tests réellement exécutés.

## Objectif
Préparer toute la bibliothèque DJ dans RekordBot, accessible depuis plusieurs appareils, puis projeter les morceaux validés dans Rekordbox sur Windows. Nouvelle bibliothèque vide ; aucune migration des anciennes données. Conserver une sauvegarde de l'ancienne bibliothèque avant toute expérimentation.

## Décisions validées
- Monorepo modulaire pour le logiciel ; dépôt Git privé distinct pour la bibliothèque. Aucun audio, secret, fichier de base propriétaire ou données personnelles dans le dépôt logiciel public.
- YAML déclaratif par morceau, validé via JSON Schema après parsing strict. Réutiliser les contrats existants, sans assimiler le schéma de bibliothèque au format d'import C#.
- Dépôt manuel des fichiers audio, indépendant de la capture de métadonnées Spotify/Shazam/ISRC ; pas de téléchargement automatique dans le MVP.
- Taxonomie contrôlée ; IA propose des ajouts, utilisateur seul les accepte.
- Analyse de la structure musicale et cues dynamiques. Mastra suggère, RekordBot applique ses règles. Validation humaine globale par morceau.
- Synchronisation Windows automatique au démarrage de session et lors des mises à jour, seulement lorsque Rekordbox est fermé pour les mutations directes. Cache audio local, mix hors connexion. Aucune remontée automatique d'édition Rekordbox dans la source de vérité.

## Architecture proposée
```mermaid
flowchart TD
    J[Jean Calcul / mobile] --> S[API RekordBot]
    W[Web validation] <--> S
    I[Dossier audio manuel] --> S
    S <--> A[Analyse audio]
    S <--> M[Mastra homelab]
    S --> P[Propositions et brouillons]
    P --> V[Validation humaine]
    V --> G[Bibliothèque YAML Git privée]
    S --> F[Audio stockage homelab]
    G --> R[Manifeste de release]
    F --> R
    R --> C[Agent Windows et cache local]
    C --> B[Rekordbox]
```

## État et sources
| Brique | État | Action |
|---|---|---|
| C# / CueGen | Import 2.0, matching, cues, sauvegardes observés ; import initial testé selon utilisateur | Garder le code, vérifier la nécessité d'analyse native et les versions supportées |
| Workflow Python | Contrats, jobs, validation et export présents ; taxonomy et README divergent | Auditer et aligner, ne pas dupliquer |
| Analyse et propositions | En cours / bien avancées selon utilisateur ; moteur avancé non configuré dans le dépôt Python observé | Retrouver le code et mesurer la qualité |
| Mobile | Capture Spotify/Shazam, ISRC, brouillons, file hors ligne, backend d'enrichissement | Adapter le transport Airtable vers API, réutiliser l'UX |
| Interface web/waveform | Existante selon utilisateur, code non localisé dans GitHub | Rechercher avant de reconstruire |
| Git YAML, serveur homelab, agent Windows | À réaliser ou confirmer | Implémenter par jalons |

Sources : [moteur C#](../../AIRTABLE_SYNC.md), [instructions agent](../../AGENTS.md), [audit existant](../agent/08_workflow_adaptation.md), [workflow Python](https://github.com/Loe159/rekordbox-ai-worflow), [mobile](https://github.com/Loe159/Rekordbot-mobile). Les audits historiques peuvent être obsolètes : vérifier le code courant. L'ancien audit workflow est conservé pour contexte ; les décisions de cette roadmap remplacent ses objectifs de validation progressive et de téléchargement.

## Organisation cible (pas encore créée)
- `server/` API, orchestration, stockage, état des jobs
- `web/` interface à retrouver
- `mobile/` Android existant
- `analysis/` moteur audio et adaptateurs
- `adapters/rekordbox/` projets C# existants, déplacement seulement après baseline
- `shared/` schémas, taxonomie par défaut, exemples et contrats
- `infra/` déploiement reproductible et configuration sans secrets
- `tests/` contrats interlangages et tests bout-en-bout

Préserver historique, licences et provenance des dépôts. Ne pas rendre public du code privé sans revue et autorisation. Le dépôt de données reste privé ; seul le service de bibliothèque peut écrire sur sa branche de référence.

## Exécution
Lire [architecture](architecture.md), [phases et critères](phases.md), [boucle agentique](agent-loop.md) et [manifest machine-readable](phases.json). Commencer par P0 ; mener P1 et le spike P2 sans modifier la bibliothèque réelle. Le premier objectif produit est le parcours complet d'un seul morceau.
