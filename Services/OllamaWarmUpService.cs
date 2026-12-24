namespace Survey_Certification_App.Services
{
    /// <summary>
    /// At backend start-up, asks Ollama to load the AI model into memory in
    /// the background. Never blocks start-up and never fails it: if Ollama is
    /// not running, the AI button simply reports that later.
    /// </summary>
    public class OllamaWarmUpService : BackgroundService
    {
        private readonly IServiceProvider _services;
        private readonly ILogger<OllamaWarmUpService> _logger;

        public OllamaWarmUpService(IServiceProvider services, ILogger<OllamaWarmUpService> logger)
        {
            _services = services;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                using var scope = _services.CreateScope();
                var suggestions = scope.ServiceProvider.GetRequiredService<OllamaRemarkSuggestionService>();
                await suggestions.WarmUpAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Ollama warm-up skipped: {Message}", ex.Message);
            }
        }
    }
}
