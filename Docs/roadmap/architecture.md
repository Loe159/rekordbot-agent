# Contrats d'architecture

## Source de vérité et stockage
Le dépôt privé de bibliothèque contient `tracks/<uuid>.yaml`, `playlists/<uuid>.yaml`, `taxonomy.yaml`, et une version de schéma. Identité interne UUID stable, indépendante du chemin et de l'ISRC. ISRC/Spotify ID identifient un enregistrement, mais un remix, edit ou mastering différent peut demander un identifiant distinct. SHA-256 identifie les octets audio ; garder la relation version/audio explicite. Audio sur stockage homelab séparé ; sauvegarde indépendante de Git, avec test de restauration. Pas de Git LFS pour le MVP. Catalogue/index reconstruisible depuis Git ; moteur de DB à décider après mesure (SQLite local ou autre). État des jobs, cache et propositions non validées hors de la branche publiée ; persistance nécessaire en cas de redémarrage.

Exemple illustratif de document validé (le schéma exact est un livrable P3) :
```yaml
schema_version: "1.0"
id: "00fca91e-e16d-4cc9-a9a3-6f70b5d845be"
identity:
  title: "Example Track"
  artists: ["Example Artist"]
  isrc: null
  spotify_id: null
audio:
  sha256: "<sha256>"
  relative_path: "objects/<sha256>.flac"
  duration_ms: 240000
classification:
  genres: ["House"]
  mood: "Joie"
  energy: 3
  situations: ["Main Floor"]
  year_origin: []
preparation:
  bpm: 124
  hot_cues:
    - {slot: A, position_ms: 0, role: intro}
  memory_cues: []
review:
  status: approved
  proposal_id: "<id>"
  approved_at: "2026-11-30T19:00:00Z"
```
Exemple volontairement incomplet : pas un fixture prêt à exporter. Les valeurs et couleurs canoniques viennent de la taxonomie validée. JSON Schema est le contrat structurel ; règles métier interchamps séparées. Refuser clés YAML dupliquées, tags exécutables, champs inconnus, chemins absolus et traversal. Parser sûr et sérialisation stable ; une modification approuvée = commit atomique ; auteur humain/service et révision de base. Conflit de révision : 409, afficher diff et revalider ; jamais force push. Retour arrière par revert puis nouvelle release.

## Flux d'import
1. Capture d'un lien ou identifiants ; persistance idempotente, enrichissement non bloquant.
2. Dépôt manuel de fichier dans inbox ; attendre fin de copie, inspecter ffprobe, métadonnées et empreinte ; chemin géré, aucune suppression automatique de l'original.
3. Associer explicitement par Spotify ID fiable puis ISRC ; fallback titre/artiste/version/durée avec règles testées. Éditions ambiguës -> choix humain ; pas de titre seul ni de matching flou silencieux.
4. Lancer analyse audio versionnée par hash et version moteur ; stocker résultats/forme d'onde en cache dérivé.
5. Mastra propose classification et cues, validés par schéma et règles métier. Une seule page de validation globale (audio, waveform, beatgrid, mood, énergie, genres, situations, cues, playlists). Corriger et approuver. Un changement de l'audio ou de la taxonomie invalide les propositions concernées.
6. Publication YAML et génération déterministe du manifeste/export C#.
États envisagés : awaiting_audio, ambiguous, analyzing, review_required, approved, published, error. État de livraison distinct par client : pending, downloading, awaiting_native_analysis, applying, synced, blocked, error. Un échec d'export ne rétrograde pas la validation métier.

## Mastra et audio
RekordBot expose une interface versionnée de soumission/résultat de jobs, avec clé d'idempotence, timeouts, retries limités, correlation ID, version de modèle/prompt et entrée hachée. Mastra ne possède ni accès Git en écriture, ni accès direct à master.db. Les réponses non conformes deviennent erreurs visibles, jamais des approbations. Un agent de curation et un agent de propositions cues suffisent initialement ; préférer détection DSP / beatgrid / sections à l'invention par LLM de timestamps. Définir des tests de précision, cas sans drop et tempo variable. Conventions de slots existantes utilisables si elles restent utiles ; pas de cue artificiel pour satisfaire A/C/E. Réconcilier cette règle avec les validations 2.0 avant export. L'IA peut proposer un tag inconnu séparément ; pas de changement de taxonomie sans validation distincte.
Rendre l'édition manuelle possible même si Mastra est en panne. Pas de choix définitif de moteur audio ni de stack serveur avant inventaire.

## Projection Rekordbox
Le manifeste contient révision Git, schéma, version adaptateur, entrées/empreintes audio et hash du contrat d'import. Résoudre les chemins côté Windows ; cache téléchargé via fichier temporaire et hash vérifié. Planifier diff, dry-run, verrou par bibliothèque, vérification processus fermé, sauvegarde DB + fichiers ANLZ touchés, transaction, contrôle post-application, rollback. Aucun écrasement de données non gérées. Pas de suppression automatique dans le MVP ; tombstone explicite et revue ultérieure. Aucune écriture réseau directe de master.db.
Point critique : import initial déjà testé, mais analyse Rekordbox requise selon utilisateur. Spike compare analyse native assistée (fallback explicite), procédure native automatisable supportée, et écriture complète DB/ANLZ uniquement sur fixtures. Choisir après preuve sur version réellement utilisée. Ne pas prétendre à un mode headless officiel ; si intervention native nécessaire, bloquer proprement et reprendre ensuite. Pas d'automatisation fragile d'interface sans validation explicite. L'agent n'applique que les révisions approuvées et peut reprendre après interruption.
