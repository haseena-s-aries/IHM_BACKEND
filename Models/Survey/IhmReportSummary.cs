using System.ComponentModel.DataAnnotations;

namespace Survey_Certification_App.Models.Survey
{
    /// <summary>
    /// Short summary of a survey (key findings, recommendations, pending
    /// actions), kept separate from the IHM report. One per job.
    /// </summary>
    public class IhmReportSummary
    {
        public int Id { get; set; }

        public int SurveyJobId { get; set; }

        public string? KeyFindings { get; set; }

        public string? Recommendations { get; set; }

        /// <summary>Internal: not shown to clients.</summary>
        public string? PendingActions { get; set; }

        /// <summary>The draft as generated, before any edits (JSON).</summary>
        public string? GeneratedDraftJson { get; set; }

        /// <summary>ai | facts | manual</summary>
        [MaxLength(20)]
        public string Source { get; set; } = "manual";

        public bool IsAiAssisted { get; set; }

        [MaxLength(100)]
        public string? Model { get; set; }

        public DateTime? GeneratedAt { get; set; }

        public int? GeneratedByUserId { get; set; }

        public DateTime UpdatedAt { get; set; }

        public int? UpdatedByUserId { get; set; }
    }
}
