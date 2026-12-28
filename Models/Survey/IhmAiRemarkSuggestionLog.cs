namespace Survey_Certification_App.Models.Survey
{
    /// <summary>
    /// One row each time a surveyor applies ("Use") an AI remark suggestion to
    /// a checkpoint. Keeps the surveyor's original text next to what the AI
    /// suggested, so AI-assisted remarks can be traced. Undo marks it undone.
    /// </summary>
    public class IhmAiRemarkSuggestionLog
    {
        public int Id { get; set; }
        public int SurveyJobId { get; set; }
        public int IhmCheckpointId { get; set; }
        public int? UserId { get; set; }
        public DateTime UsedAt { get; set; }

        /// <summary>remarks, location or both.</summary>
        public string AppliedTo { get; set; } = "";
        /// <summary>web or mobile.</summary>
        public string Source { get; set; } = "";

        public string? OriginalRemarks { get; set; }
        public string? OriginalLocationRemarks { get; set; }
        public string? SuggestedRemarks { get; set; }
        public string? SuggestedLocationRemarks { get; set; }

        public string? Observation { get; set; }
        public string? Condition { get; set; }
        public string? Recommendation { get; set; }
        public string? Severity { get; set; }
        public bool RequiresFollowUp { get; set; }
        public string? Model { get; set; }

        public bool IsUndone { get; set; }
        public DateTime? UndoneAt { get; set; }
    }
}
