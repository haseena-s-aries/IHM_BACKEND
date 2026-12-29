using System.ComponentModel.DataAnnotations;

namespace Survey_Certification_App.Models.Survey
{
    /// <summary>
    /// Recommendation for a checkpoint (corrective action, numbered steps,
    /// priority, follow-up), approved by a surveyor. One per checkpoint.
    /// Not part of the IHM report; used on the checkpoint and in the survey summary.
    /// </summary>
    public class IhmCheckpointRecommendation
    {
        public int Id { get; set; }

        public int IhmCheckpointId { get; set; }

        public int SurveyJobId { get; set; }

        public string Action { get; set; } = "";

        /// <summary>Steps, one per line (without numbers).</summary>
        public string? Steps { get; set; }

        /// <summary>High | Medium | Low</summary>
        [MaxLength(10)]
        public string Priority { get; set; } = "Medium";

        public bool RequiresFollowUp { get; set; }

        public bool IsAiAssisted { get; set; }

        [MaxLength(100)]
        public string? Model { get; set; }

        /// <summary>The AI draft before the surveyor's edits (JSON).</summary>
        public string? AiDraftJson { get; set; }

        /// <summary>The checkpoint remarks when it was approved, to notice later changes.</summary>
        public string? RemarksAtApproval { get; set; }

        public int? ApprovedByUserId { get; set; }

        public DateTime ApprovedAt { get; set; }

        public DateTime UpdatedAt { get; set; }
    }
}
