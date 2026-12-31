# Boucle de développement agentique

S'appuyer sur LoopForge si présent ; vérifier sa version et ses commandes avant usage. Ce document n'installe pas LoopForge et ne prétend pas fournir un pack natif. Les agents applicatifs Mastra sont distincts des agents de développement.

## Cycle par phase
1. Intake : lire AGENTS.md, roadmap et manifest ; sélectionner une phase dont les dépendances sont satisfaites. Définir scope et tests objectifs.
2. Research (lecture seule) : inspecter sources, retrouver briques, exécuter uniquement les lectures autorisées ; noter SHA, preuves et limites dans research.md. Aucun secret.
3. Plan (lecture seule du code) : plan.md décrit fichiers à modifier, tests avant/après, non-objectifs, migrations et rollback ; demander approbation humaine avant implémentation.
4. Develop : branche isolée, patch minimal, tests locaux ; ne pas déplacer ou réécrire inutilement. Ne pas modifier les autres dépôts ni les systèmes réels sans autorisation distincte.
5. Verify : commandes déterministes, résultats et exit codes dans verification.md ; échec -> corriger, maximum 3 itérations puis état blocked et diagnostic. Ne jamais modifier tests pour faire passer un défaut ; mettre à jour un test seulement si contrat modifié et approuvé.
6. Review : agent indépendant en lecture seule compare diff, critères, risques, tests et preuves. review.md conclut PASS/FAIL/BLOCKED.
7. Publish : PR brouillon avec liens aux preuves ; merge après revue humaine. Mettre à jour manifest seulement si critères passés et preuves accessibles. Phase suivante seulement après satisfaction des dépendances.

Les artefacts de run peuvent rester hors du dépôt ; les preuves publiées doivent être expurgées (pas de secrets, de chemins personnels ou de données réelles). Exemple de fiche de preuve : phase, commit, environnement, commande, code retour, résumé, chemin d'artefact, limitations. Ne jamais traiter un message d'agent comme preuve de test.

## Commandes
Socle : `python3 tools/verify_agent_foundation.py` puis `python3 -m unittest discover -s tools/tests -p 'test_*.py'`.
Baseline C# existante : `dotnet restore`, `dotnet build -c Release`, `dotnet test CueGen.Test/CueGen.Test.csproj` (voir Docs/agent/06_build_test_run.md).
Python amont : vérifier le runner et les dépendances du dépôt avant de fixer la commande ; Android : Gradle lint/test/assemble documentés dans son README. Ne pas présumer que ces tests sont déjà présents dans le monorepo.

## Garde-fous non négociables
DB Rekordbox réelle jamais utilisée par tests, copie isolée et backup vérifié, arrêt de Rekordbox pendant écritures, dry-run sans mutation, aucune opération de stems implicite. Autorisations explicites pour opérations réelles. Interdire écriture directe par Mastra. Contrats et taxonomie communs ; changements incompatibles avec migration versionnée. Si UI non retrouvée ou environnement Windows indisponible, déclarer blocage ou preuve manquante ; pas de validation fictive.

## Première mission à donner à un agent
P0 : inventorier les trois dépôts et les projets locaux autorisés, retrouver l'interface waveform et le moteur audio, identifier précisément les divergences entre contrat historique et import 2.0, établir la baseline reproductible. Livrer research.md, matrice de réutilisation, commandes et résultats, puis plan.md pour P1/P2. Aucune modification du code de production dans P0.
