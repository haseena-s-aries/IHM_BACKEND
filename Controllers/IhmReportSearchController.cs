using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Survey_Certification_App.Services;

namespace Survey_Certification_App.Controllers
{
    /// <summary>
    /// Natural-language report search. Read-only; results are limited to the
    /// jobs the signed-in user can already see. Clients never get pending actions.
    /// </summary>
    [Route("api/ihm-search")]
    [ApiController]
    [Authorize]
    public class IhmReportSearchController : ControllerBase
    {
        private readonly IhmReportSearchService _search;

        public IhmReportSearchController(IhmReportSearchService search)
        {
            _search = search;
        }

        public sealed class ReportSearchRequest
        {
            /// <summary>The question, e.g. "Show all vessels with open corrosion recommendations".</summary>
            public string? Question { get; set; }
            /// <summary>Optional: filters edited on the page. When given, the AI is not used.</summary>
            public ReportSearch.Filters? Filters { get; set; }
        }

        [HttpPost]
        public async Task<IActionResult> Search([FromBody] ReportSearchRequest? request, CancellationToken ct)
        {
            var result = await _search.SearchAsync(request?.Question, request?.Filters, ct);
            return Ok(result);
        }
    }
}
