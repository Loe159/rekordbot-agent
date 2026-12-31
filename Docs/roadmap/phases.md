# Phases et critères d'acceptation

Les IDs sont stables. Une phase ne passe à done qu'avec preuve reproductible, revue et mise à jour de phases.json. Les tests listés sont des objectifs ; ne pas les présenter comme exécutés. Une phase par PR si possible. Préserver l'ancien comportement pendant les déplacements.

| Phase | Livrable et critères mesurables |
|---|---|
| P0 — Inventaire | Inventaire par repo/branche/SHA, contrats, dépendances/licences, commands réellement exécutées, tests de baseline et écarts. Chercher interface web via historique, branches et environnements autorisés ; si introuvable, déclarer blocage, ne pas recréer. Rechercher moteur audio et code de classification. Distinguer code confirmé et témoignage. Scanner secrets sans valeurs ; traiter accès public avant import privé. |
| P1 — Consolidation | Plan de transfert validé, conserver provenance/historique et licences. Déplacer sans réécriture les modules déjà localisés et faire passer mêmes suites avant/après. Contrats partagés sans couplage C# / Python / Android. CI par composant. Pas de transfert privé vers public non autorisé. |
| P2 — Spike Rekordbox | Sur copie isolée : importer fichier absent, identifier les artefacts d'analyse requis, démontrer le chemin minimal jusqu'au morceau jouable. Tester une variante MP3 et FLAC, deux applications répétées, fermeture du processus, sauvegarde/restauration. Documenter version Rekordbox testée et fallback assisté si analyse native impossible à automatiser. Aucune écriture en production. |
| P3 — YAML et Git | Schéma versionné, parseur strict, règles métier et exemples synthétiques ; roundtrip stable, rejet doublons et invalides, commit atomique, conflit de révision, revert, reconstruction index. Adaptateur vers import 2.0 couvert par golden fixtures et tests C#. Créer/initialiser le dépôt privé uniquement après accord sur hébergement/visibilité. |
| P4 — API et ingestion | Capture idempotente, job persistant, dossier surveillé sans lecture de fichiers incomplets, inspection et matching réutilisés. Tests ISRC exact, version ambiguë, absence ISRC, doublon, hash, reprise après panne. Aucun téléchargement automatique. |
| P5 — Audio et Mastra | Reprendre moteur existant, adapter schéma de proposition, contrat Mastra et erreurs typées. Jeux audio synthétiques ou autorisés, métriques sections/cues et beatgrid ; fixtures de réponse IA, refus tags hors taxonomie, retry borné, panne réseau. Revue de qualité sur échantillon utilisateur, seuils fixés avant généralisation. |
| P6 — Web et validation | Retrouver et adapter UI ; forme d'onde, écoute, édition complète, statut global, proposition de nouveaux tags et conflits visibles. E2E : import, correction de cue, approbation, commit unique ; rien publié avant action humaine. Rejet/reprise sans perte de modifications. |
| P7 — Synchronisation Windows | Agent autonome au démarrage session et après changements, avec cache hors ligne et verrou. Dry-run, diff, native-analysis gate, sauvegarde DB/ANLZ, application idempotente, rollback et retry. Tester processus ouvert, coupure réseau, hash invalide, interruption après téléchargement, reprise, révision déjà appliquée. Si étape native manuelle demeure : documenter, jamais masquer. |
| P8 — Homelab et Jean Calcul | Déploiement reproductible, utilisateur non privilégié, volumes séparés, auth et accès via réseau privé, secrets hors Git, observabilité, backup/restore. Adapter mobile existant et partager depuis Jean Calcul via API. E2E sur morceau réel autorisé : partage -> fichier -> analyse -> validation -> Git -> Windows -> Rekordbox -> lecture hors ligne. Tester redémarrage et restauration. |

P2 peut démarrer après P0 en parallèle de P1 ; ne pas bloquer les travaux purement serveur sur le spike. P3 précède P4 ; P4 précède P5/P6 ; P7 dépend de P2/P3 et d'une projection validée ; P8 dépend du parcours complet. Le premier jalon fonctionnel est un morceau préparé de bout en bout, puis un petit lot représentatif avant traitement de masse.

## Definition of done
- Critères explicitement vérifiés ; preuves de tests reproductibles (commandes, exit codes, artefacts synthétiques) et limites.
- Revue humaine pour architecture, contrats incompatibles, changement de visibilité, données réelles, déploiement ou opérations destructrices.
- Aucun secret, audio commercial, copie de DB réelle ni contenu privé dans le dépôt public.
- Documentation, tests et rollback à jour ; pas de TODO masqué en succès.
