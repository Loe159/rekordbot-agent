using CueGen.Analysis;
using System;
using System.Collections.Generic;
using System.Text;

namespace CueGen
{
    /// <summary>
    /// Configuration class.
    /// </summary>
    public class Config
    {
        /// <summary>
        /// Gets or sets the database path.
        /// </summary>
        /// <value>
        /// The database path.
        /// </value>
        public string DatabasePath { get; set; }
        /// <summary>
        /// Gets or sets a value indicating whether to use SQLCipher. Default is true.
        /// </summary>
        /// <value>
        ///   <c>true</c> if using SQLCipher; otherwise, <c>false</c>.
        /// </value>
        public bool UseSqlCipher { get; set; } = true;
        /// <summary>
        /// Gets or sets a value indicating whether to create hot cues instead of memory cues.
        /// Default is false.
        /// </summary>
        /// <value>
        ///   <c>true</c> if creating hot cues; otherwise, <c>false</c>.
        /// </value>
        public bool HotCues { get; set; } = false;
        /// <summary>
        /// Gets or sets a value indicating whether to merge generated cue points with existing ones.
        /// If this is false, existing cue points will be removed.
        /// Default is true.
        /// </summary>
        /// <value>
        ///   <c>true</c> if merge; otherwise, <c>false</c>.
        /// </value>
        public bool Merge { get; set; } = true;
        /// <summary>
        /// Gets or sets the minimum distance of cue points in bars. Default is 4.
        /// </summary>
        /// <value>
        /// The minimum distance of cue points in bars.
        /// </value>
        public int MinDistanceBars { get; set; } = 4;
        /// <summary>
        /// Gets or sets a value indicating whether to perform only a dry run without changing the database.
        /// </summary>
        /// <value>
        ///   <c>true</c> if performing a dry run; otherwise, <c>false</c>.
        /// </value>
        public bool DryRun { get; set; }
        /// <summary>
        /// Gets or sets a value indicating whether workflow imports write the primary genre to the Rekordbox Genre column
        /// (djmdGenre / djmdContent.GenreID). Off by default: unverified on Rekordbox 7.
        /// </summary>
        public bool WriteGenreColumn { get; set; }
        /// <summary>
        /// Gets or sets the colors to use for cue points.
        /// </summary>
        /// <value>
        /// The colors.
        /// </value>
        public List<int> Colors { get; set; } = new();
        /// <summary>
        /// Gets or sets the maximum number of cue points to create.
        /// </summary>
        /// <value>
        /// The maximum number of cue points.
        /// </value>
        public int MaxCues { get; set; } = 8;
        /// <summary>
        /// Gets or sets the comment. The character # will be replaced by the energy level.
        /// </summary>
        /// <value>
        /// The comment.
        /// </value>
        public string Comment { get; set; }
        /// <summary>
        /// Gets or sets the file glob of track file paths to include.
        /// </summary>
        /// <value>
        /// The file glob.
        /// </value>
        public string FileGlob { get; set; }
        /// <summary>
        /// Gets or sets a value indicating whether to generate workflow Hot Cues from Rekordbox analysis.
        /// </summary>
        /// <value>
        ///   <c>true</c> to generate deterministic workflow Hot Cues; otherwise, <c>false</c>.
        /// </value>
        public bool GenerateWorkflowHotCues { get; set; }

        public bool PreserveWorkflowPlacements { get; set; }

        /// <summary>
        /// Gets or sets the map from Windows drive letters in Rekordbox track paths to local directories
        /// (for a Rekordbox library running under Wine).
        /// </summary>
        public Workflow.WorkflowPathMap PathMap { get; set; } = Workflow.WorkflowPathMap.Empty;
        /// <summary>
        /// Gets or sets a value indicating whether to remove all generated cue points.
        /// </summary>
        /// <value>
        ///   <c>true</c> if removing generated cue points; otherwise, <c>false</c>.
        /// </value>
        public bool RemoveOnly { get; set; }
        /// <summary>
        /// Gets or sets a value indicating whether to cue points to the start of the bar.
        /// </summary>
        /// <value>
        ///   <c>true</c> if snapping to bars; otherwise, <c>false</c>.
        /// </value>
        public bool SnapToBar { get; set; } = true;
        /// <summary>
        /// Gets or sets a value indicating whether generate cue points from phrases.
        /// </summary>
        /// <value>
        ///   <c>true</c> if generating cue points from phrases; otherwise, <c>false</c>.
        /// </value>
        public bool PhraseCues { get; set; }
        /// <summary>
        /// Gets or sets a value indicating whether to generate the Energy MyTag.
        /// </summary>
        /// <value>
        ///   <c>true</c> if Energy MyTag is generated; otherwise, <c>false</c>.
        /// </value>
        public bool MyTagEnergy { get; set; }
        /// <summary>
        /// Gets or sets a value indicating whether to set the color of the track according to the energy level.
        /// </summary>
        /// <value>
        ///   <c>true</c> if setting track colors to the energy level; otherwise, <c>false</c>.
        /// </value>
        public bool ColorEnergy { get; set; }
        /// <summary>
        /// Gets or sets a value indicating whether to set the color of a cue point according to its energy level.
        /// </summary>
        /// <value>
        ///   <c>true</c> if setting cue point color according to its energy level; otherwise, <c>false</c>.
        /// </value>
        public bool CueColorEnergy { get; set; } = true;
        /// <summary>
        /// Gets or sets a value indicating whether to the color of a cue point according to the phrase.
        /// </summary>
        /// <value>
        ///   <c>true</c> if setting cue point color according to phrase; otherwise, <c>false</c>.
        /// </value>
        public bool CueColorPhrase { get; set; } = true;
        /// <summary>
        /// Gets or sets the phrase group names.
        /// </summary>
        /// <value>
        /// The phrase group names.
        /// </value>
        public Dictionary<PhraseGroup, string> PhraseNames { get; set; }
        /// <summary>
        /// Gets or sets the order of phrase groups. Multiple phrase groups can have the same order value.
        /// </summary>
        /// <value>
        /// The phrase group order.
        /// </value>
        public Dictionary<PhraseGroup, int> PhraseOrder { get; set; }
        /// <summary>
        /// Gets or sets the minimum length of a phrase group in bars. Default is 4.
        /// </summary>
        /// <value>
        /// The minimum length of the phrase.
        /// </value>
        public int MinPhraseLength { get; set; } = 4;
        /// <summary>
        /// Gets or sets the minimum created date of a track.
        /// </summary>
        /// <value>
        /// The minimum created date.
        /// </value>
        public DateTime MinCreatedDate { get; set; } = DateTime.MinValue;
        /// <summary>
        /// Gets or sets the length of the active loop to be set for the first cue point in beats.
        /// Default is 0 (off).
        /// </summary>
        /// <value>
        /// The length of the active loop intro.
        /// </value>
        public int LoopIntroLength { get; set; } = 0;
        /// <summary>
        /// Gets or sets the length of the active loop to be set for the last cue point in beats.
        /// </summary>
        /// <value>
        /// The length of the active loop outro.
        /// </value>
        public int LoopOutroLength { get; set; } = 0;
        /// <summary>
        /// Gets or sets the offset in beats to set cue points at. Can be negative.
        /// </summary>
        /// <value>
        /// The cue point offset in beats.
        /// </value>
        public int CueOffset { get; set; } = 0;
         /// <summary>
        /// Gets or sets a value indicating whether to create hot cues at phrase starts and memory cues every 32 beats.
        /// When enabled, creates hot cues (up to 16) at the start of each new phrase and memory cues every 32 beats within phrases.
        /// </summary>
        /// <value>
        ///   <c>true</c> if creating phrase hot cues and memory cues; otherwise, <c>false</c>.
        /// </value>
        public bool PhraseHotCuesMemoryCues { get; set; } = false;
        /// <summary>
        /// Gets or sets a value indicating whether to perform stem separation using Demucs.
        /// When enabled, audio tracks will be separated into vocals and instrumental stems.
        /// </summary>
        /// <value>
        ///   <c>true</c> if performing stem separation; otherwise, <c>false</c>.
        /// </value>
        public bool SeparateStems { get; set; } = false;
        /// <summary>
        /// Gets or sets the output directory for separated stems.
        /// </summary>
        /// <value>
        /// The output directory path for stems.
        /// </value>
        public string StemsOutputDirectory { get; set; }
        /// <summary>
        /// Gets or sets the Demucs command or executable path.
        /// </summary>
        /// <value>
        /// The Demucs command. Default is "python -m demucs".
        /// </value>
        public string DemucsCommand { get; set; } = "python";
        /// <summary>
        /// Gets or sets the Demucs model to use for separation.
        /// </summary>
        /// <value>
        /// The Demucs model name. Default is "htdemucs".
        /// </value>
        public string DemucsModel { get; set; } = "htdemucs";
        /// <summary>
        /// Gets or sets the Soundcharts App ID.
        /// </summary>
        public string SoundchartsAppId { get; set; }
        /// <summary>
        /// Gets or sets the Soundcharts API Key.
        /// </summary>
        public string SoundchartsApiKey { get; set; }
        /// <summary>
        /// When enabled, fetches and updates track metadata from Soundcharts.
        /// </summary>
        public bool UpdateFromSoundcharts { get; set; } = false;
        /// <summary>
        /// Gets or sets the Beatport Client ID.
        /// </summary>
        public string BeatportClientId { get; set; }
        /// <summary>
        /// Gets or sets the Beatport Client Secret.
        /// </summary>
        public string BeatportClientSecret { get; set; }
        /// <summary>
        /// Gets or sets the Beatport Access Token.
        /// </summary>
        public string BeatportAccessToken { get; set; }
        /// <summary>
        /// Gets or sets the Beatport Refresh Token.
        /// </summary>
        public string BeatportRefreshToken { get; set; }
        /// <summary>
        /// Gets or sets the Beatport Redirect URI.
        /// </summary>
        public string BeatportRedirectUri { get; set; } = "http://localhost";
        /// <summary>
        /// When enabled, fetches and updates track metadata from Beatport.
        /// </summary>
        public bool UpdateFromBeatport { get; set; } = false;

        /// <summary>
        /// Gets or sets the Beatport username.
        /// </summary>
        public string BeatportUsername { get; set; }

        /// <summary>
        /// Gets or sets the Beatport password.
        /// </summary>
        public string BeatportPassword { get; set; }
    }
}
