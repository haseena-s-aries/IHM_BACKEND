using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Survey_Certification_App.Data;
using Survey_Certification_App.IemailserviceInterface;
using Survey_Certification_App.Models;
using Survey_Certification_App.Services;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = null;
});

builder.Services.Configure<IISServerOptions>(options =>
{
    options.MaxRequestBodySize = null;
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = long.MaxValue;
    options.ValueLengthLimit = int.MaxValue;
    options.MultipartHeadersLengthLimit = int.MaxValue;
});

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

// Db
builder.Services.AddDbContext<ApplicationDbContext>(opts =>
    opts.UseSqlServer(builder.Configuration.GetConnectionString("dbconn")));


// ------------------------------------------------------
// 1) Controllers
// ------------------------------------------------------
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Survey_Certification_App.Services.AccessScopeService>();
builder.Services.AddScoped<Survey_Certification_App.Services.IhmReportQualityService>();
builder.Services.AddScoped<Survey_Certification_App.Services.IhmReportSearchService>();
builder.Services.AddScoped<Survey_Certification_App.Services.IhmReportSummaryService>();
builder.Services.AddScoped<Survey_Certification_App.Services.IhmRecommendationService>();
// AI suggestions for checkpoint remarks, from a self-hosted Ollama server.
builder.Services.AddHttpClient<Survey_Certification_App.Services.OllamaRemarkSuggestionService>(client =>
{
    var baseUrl = builder.Configuration["Ollama:BaseUrl"];
    client.BaseAddress = new Uri(string.IsNullOrWhiteSpace(baseUrl) ? "http://localhost:11434/" : baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(
        int.TryParse(builder.Configuration["Ollama:TimeoutSeconds"], out var seconds) && seconds > 0 ? seconds : 60);
});
// AI check of checkpoint photos for visible defects (Google Gemini API).
builder.Services.AddHttpClient<Survey_Certification_App.Services.GeminiPhotoCheckService>(client =>
{
    var baseUrl = builder.Configuration["Gemini:BaseUrl"];
    client.BaseAddress = new Uri(string.IsNullOrWhiteSpace(baseUrl)
        ? "https://generativelanguage.googleapis.com/"
        : baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(
        int.TryParse(builder.Configuration["Gemini:PhotoTimeoutSeconds"], out var seconds) && seconds > 0 ? seconds : 90);
});
// Translation of remarks in any language to English (Google Gemini API).
builder.Services.AddHttpClient<Survey_Certification_App.Services.GeminiTranslationService>(client =>
{
    var baseUrl = builder.Configuration["Gemini:BaseUrl"];
    client.BaseAddress = new Uri(string.IsNullOrWhiteSpace(baseUrl)
        ? "https://generativelanguage.googleapis.com/"
        : baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(
        int.TryParse(builder.Configuration["Gemini:TimeoutSeconds"], out var seconds) && seconds > 0 ? seconds : 30);
});
builder.Services.AddHttpClient<Survey_Certification_App.Services.GeminiSearchParser>(client =>
{
    var baseUrl = builder.Configuration["Gemini:BaseUrl"];
    client.BaseAddress = new Uri(string.IsNullOrWhiteSpace(baseUrl)
        ? "https://generativelanguage.googleapis.com/"
        : baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(
        int.TryParse(builder.Configuration["Gemini:TimeoutSeconds"], out var seconds) && seconds > 0 ? seconds : 30);
});
// Load the AI model into memory when the backend starts (and keep it there),
// so the first "AI suggestion" tap does not wait for the model to load.
builder.Services.AddHostedService<Survey_Certification_App.Services.OllamaWarmUpService>();
builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            var firstError = context.ModelState
                .Where(x => x.Value?.Errors.Count > 0)
                .SelectMany(x => x.Value!.Errors.Select(e => new
                {
                    field = x.Key,
                    message = string.IsNullOrWhiteSpace(e.ErrorMessage)
                        ? "Invalid value."
                        : e.ErrorMessage
                }))
                .FirstOrDefault();

            return new BadRequestObjectResult(new
            {
                message = firstError?.message ?? "Validation failed",
                errors = context.ModelState
                    .Where(x => x.Value?.Errors.Count > 0)
                    .Select(x => new
                    {
                        field = x.Key,
                        errors = x.Value!.Errors.Select(e => e.ErrorMessage).ToList()
                    })
                    .ToList()
            });
        };
    })
    .AddJsonOptions(x => x.JsonSerializerOptions.PropertyNameCaseInsensitive = true);

// ------------------------------------------------------
// 2) JWT configuration  (MUST MATCH CENTRAL AUTH API)
// ------------------------------------------------------
var jwtKey = builder.Configuration["Jwt:Key"] ?? "THIS_SHOULD_BE_A_LONG_RANDOM_SECRET_KEY"; // same as CentralAuth
var jwtIssuer = builder.Configuration["Jwt:Issuer"] ?? "https://auth.mycompany.com";
var jwtAudience = builder.Configuration["Jwt:Audience"] ?? "my-apps";

// Optional: bind JwtSettings if you need it somewhere else
builder.Services.Configure<JwtSettings>(
    builder.Configuration.GetSection("Jwt"));

// Add Authentication + JWT Bearer
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtIssuer,
            ValidAudience = jwtAudience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
        };
    });

builder.Services.AddAuthorization();



// ------------------------------------------------------
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

// ------------------------------------------------------
// 5) Swagger with JWT support
// ------------------------------------------------------
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "Enter JWT as: Bearer {token}",
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[]{}
        }
    });
});

// ------------------------------------------------------
// 6) Other services
// ------------------------------------------------------
builder.Services.AddSingleton<IhmMarkedImageQueue>();
builder.Services.AddSingleton<IIhmMarkedImageQueue>(sp =>
    sp.GetRequiredService<IhmMarkedImageQueue>());
builder.Services.AddHostedService(sp =>
    sp.GetRequiredService<IhmMarkedImageQueue>());
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await db.Database.ExecuteSqlRawAsync("""
        IF OBJECT_ID('dbo.SurveyJobs', 'U') IS NOT NULL
        BEGIN
            IF COL_LENGTH('dbo.SurveyJobs', 'VesselId') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD VesselId INT NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'VesselSnapshotJson') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD VesselSnapshotJson NVARCHAR(MAX) NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'ProjectId') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD ProjectId INT NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'SurveyDate') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD SurveyDate DATETIME2 NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'AssignedUserId') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD AssignedUserId INT NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'AssignedManagerId') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD AssignedManagerId INT NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'UpdatedAt') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD UpdatedAt DATETIME2 NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'AuditPort') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD AuditPort NVARCHAR(MAX) NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'AuditAddress') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD AuditAddress NVARCHAR(MAX) NULL;

            IF COL_LENGTH('dbo.SurveyJobs', 'CreatedByUserId') IS NULL
                ALTER TABLE dbo.SurveyJobs ADD CreatedByUserId INT NOT NULL
                    CONSTRAINT DF_SurveyJobs_CreatedByUserId DEFAULT (0) WITH VALUES;
        END

        IF OBJECT_ID('dbo.SurveyAssignments', 'U') IS NULL
            AND OBJECT_ID('dbo.SurveyJobs', 'U') IS NOT NULL
        BEGIN
            CREATE TABLE dbo.SurveyAssignments
            (
                Id INT IDENTITY(1,1) NOT NULL
                    CONSTRAINT PK_SurveyAssignments PRIMARY KEY,
                SurveyJobId INT NOT NULL,
                SurveyorUserId INT NOT NULL,
                AssignedByUserId INT NOT NULL,
                AssignedAt DATETIME2 NOT NULL
                    CONSTRAINT DF_SurveyAssignments_AssignedAt DEFAULT SYSUTCDATETIME(),
                Status NVARCHAR(MAX) NOT NULL
                    CONSTRAINT DF_SurveyAssignments_Status DEFAULT N'Assigned',
                CONSTRAINT FK_SurveyAssignments_SurveyJobs_SurveyJobId
                    FOREIGN KEY (SurveyJobId) REFERENCES dbo.SurveyJobs(Id) ON DELETE CASCADE
            );
            CREATE INDEX IX_SurveyAssignments_SurveyJobId
                ON dbo.SurveyAssignments(SurveyJobId);
            CREATE INDEX IX_SurveyAssignments_SurveyorUserId
                ON dbo.SurveyAssignments(SurveyorUserId);
        END

        IF OBJECT_ID('dbo.SurveyAssignments', 'U') IS NOT NULL
        BEGIN
            IF COL_LENGTH('dbo.SurveyAssignments', 'SurveyJobId') IS NULL
                ALTER TABLE dbo.SurveyAssignments ADD SurveyJobId INT NOT NULL
                    CONSTRAINT DF_SurveyAssignments_SurveyJobId DEFAULT (0) WITH VALUES;

            IF COL_LENGTH('dbo.SurveyAssignments', 'SurveyorUserId') IS NULL
                ALTER TABLE dbo.SurveyAssignments ADD SurveyorUserId INT NOT NULL
                    CONSTRAINT DF_SurveyAssignments_SurveyorUserId DEFAULT (0) WITH VALUES;

            IF COL_LENGTH('dbo.SurveyAssignments', 'AssignedByUserId') IS NULL
                ALTER TABLE dbo.SurveyAssignments ADD AssignedByUserId INT NOT NULL
                    CONSTRAINT DF_SurveyAssignments_AssignedByUserId DEFAULT (0) WITH VALUES;

            IF COL_LENGTH('dbo.SurveyAssignments', 'AssignedAt') IS NULL
                ALTER TABLE dbo.SurveyAssignments ADD AssignedAt DATETIME2 NOT NULL
                    CONSTRAINT DF_SurveyAssignments_AssignedAt DEFAULT SYSUTCDATETIME() WITH VALUES;

            IF COL_LENGTH('dbo.SurveyAssignments', 'Status') IS NULL
                ALTER TABLE dbo.SurveyAssignments ADD Status NVARCHAR(MAX) NOT NULL
                    CONSTRAINT DF_SurveyAssignments_Status DEFAULT N'Assigned' WITH VALUES;
        END

        IF OBJECT_ID('dbo.SurveyUploadedFiles', 'U') IS NULL
            AND OBJECT_ID('dbo.SurveyJobs', 'U') IS NOT NULL
        BEGIN
            CREATE TABLE dbo.SurveyUploadedFiles
            (
                Id INT IDENTITY(1,1) NOT NULL
                    CONSTRAINT PK_SurveyUploadedFiles PRIMARY KEY,
                SurveyJobId INT NOT NULL,
                OriginalFileName NVARCHAR(255) NOT NULL,
                StoredFileName NVARCHAR(255) NOT NULL,
                FilePath NVARCHAR(500) NOT NULL,
                FileType NVARCHAR(100) NULL,
                ContentType NVARCHAR(100) NULL,
                SizeBytes BIGINT NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_SizeBytes DEFAULT (0),
                UploadedByUserId INT NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_UploadedByUserId DEFAULT (0),
                UploadedAt DATETIME2 NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_UploadedAt DEFAULT SYSUTCDATETIME(),
                CONSTRAINT FK_SurveyUploadedFiles_SurveyJobs_SurveyJobId
                    FOREIGN KEY (SurveyJobId) REFERENCES dbo.SurveyJobs(Id) ON DELETE CASCADE
            );
            CREATE INDEX IX_SurveyUploadedFiles_SurveyJobId
                ON dbo.SurveyUploadedFiles(SurveyJobId);
        END

        IF OBJECT_ID('dbo.SurveyUploadedFiles', 'U') IS NOT NULL
        BEGIN
            IF COL_LENGTH('dbo.SurveyUploadedFiles', 'OriginalFileName') IS NULL
                ALTER TABLE dbo.SurveyUploadedFiles ADD OriginalFileName NVARCHAR(255) NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_OriginalFileName DEFAULT N'' WITH VALUES;

            IF COL_LENGTH('dbo.SurveyUploadedFiles', 'StoredFileName') IS NULL
                ALTER TABLE dbo.SurveyUploadedFiles ADD StoredFileName NVARCHAR(255) NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_StoredFileName DEFAULT N'' WITH VALUES;

            IF COL_LENGTH('dbo.SurveyUploadedFiles', 'FilePath') IS NULL
                ALTER TABLE dbo.SurveyUploadedFiles ADD FilePath NVARCHAR(500) NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_FilePath DEFAULT N'' WITH VALUES;

            IF COL_LENGTH('dbo.SurveyUploadedFiles', 'FileType') IS NULL
                ALTER TABLE dbo.SurveyUploadedFiles ADD FileType NVARCHAR(100) NULL;

            IF COL_LENGTH('dbo.SurveyUploadedFiles', 'ContentType') IS NULL
                ALTER TABLE dbo.SurveyUploadedFiles ADD ContentType NVARCHAR(100) NULL;

            IF COL_LENGTH('dbo.SurveyUploadedFiles', 'SizeBytes') IS NULL
                ALTER TABLE dbo.SurveyUploadedFiles ADD SizeBytes BIGINT NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_SizeBytes DEFAULT (0) WITH VALUES;

            IF COL_LENGTH('dbo.SurveyUploadedFiles', 'UploadedByUserId') IS NULL
                ALTER TABLE dbo.SurveyUploadedFiles ADD UploadedByUserId INT NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_UploadedByUserId DEFAULT (0) WITH VALUES;

            IF COL_LENGTH('dbo.SurveyUploadedFiles', 'UploadedAt') IS NULL
                ALTER TABLE dbo.SurveyUploadedFiles ADD UploadedAt DATETIME2 NOT NULL
                    CONSTRAINT DF_SurveyUploadedFiles_UploadedAt DEFAULT SYSUTCDATETIME() WITH VALUES;
        END

        IF OBJECT_ID('dbo.IhmAiRemarkSuggestionLogs', 'U') IS NULL
            AND OBJECT_ID('dbo.IhmCheckpoints', 'U') IS NOT NULL
        BEGIN
            CREATE TABLE dbo.IhmAiRemarkSuggestionLogs
            (
                Id INT IDENTITY(1,1) NOT NULL
                    CONSTRAINT PK_IhmAiRemarkSuggestionLogs PRIMARY KEY,
                SurveyJobId INT NOT NULL,
                IhmCheckpointId INT NOT NULL,
                UserId INT NULL,
                UsedAt DATETIME2 NOT NULL,
                AppliedTo NVARCHAR(20) NOT NULL,
                Source NVARCHAR(20) NOT NULL,
                OriginalRemarks NVARCHAR(MAX) NULL,
                OriginalLocationRemarks NVARCHAR(MAX) NULL,
                SuggestedRemarks NVARCHAR(MAX) NULL,
                SuggestedLocationRemarks NVARCHAR(MAX) NULL,
                Observation NVARCHAR(MAX) NULL,
                Condition NVARCHAR(MAX) NULL,
                Recommendation NVARCHAR(MAX) NULL,
                Severity NVARCHAR(20) NULL,
                RequiresFollowUp BIT NOT NULL CONSTRAINT DF_IhmAiRemarkSuggestionLogs_RequiresFollowUp DEFAULT 0,
                Model NVARCHAR(100) NULL,
                IsUndone BIT NOT NULL CONSTRAINT DF_IhmAiRemarkSuggestionLogs_IsUndone DEFAULT 0,
                UndoneAt DATETIME2 NULL,
                CONSTRAINT FK_IhmAiRemarkSuggestionLogs_IhmCheckpoints_IhmCheckpointId
                    FOREIGN KEY (IhmCheckpointId)
                    REFERENCES dbo.IhmCheckpoints(Id) ON DELETE CASCADE
            );
            CREATE INDEX IX_IhmAiRemarkSuggestionLogs_IhmCheckpointId
                ON dbo.IhmAiRemarkSuggestionLogs(IhmCheckpointId);
            CREATE INDEX IX_IhmAiRemarkSuggestionLogs_SurveyJobId
                ON dbo.IhmAiRemarkSuggestionLogs(SurveyJobId);
        END

        IF OBJECT_ID('dbo.IhmCheckpointRecommendations', 'U') IS NULL
        BEGIN
            CREATE TABLE dbo.IhmCheckpointRecommendations
            (
                Id INT IDENTITY(1,1) NOT NULL
                    CONSTRAINT PK_IhmCheckpointRecommendations PRIMARY KEY,
                IhmCheckpointId INT NOT NULL,
                SurveyJobId INT NOT NULL,
                Action NVARCHAR(MAX) NOT NULL,
                Steps NVARCHAR(MAX) NULL,
                Priority NVARCHAR(10) NOT NULL CONSTRAINT DF_IhmCheckpointRecommendations_Priority DEFAULT 'Medium',
                RequiresFollowUp BIT NOT NULL CONSTRAINT DF_IhmCheckpointRecommendations_RequiresFollowUp DEFAULT 0,
                IsAiAssisted BIT NOT NULL CONSTRAINT DF_IhmCheckpointRecommendations_IsAiAssisted DEFAULT 0,
                Model NVARCHAR(100) NULL,
                AiDraftJson NVARCHAR(MAX) NULL,
                RemarksAtApproval NVARCHAR(MAX) NULL,
                ApprovedByUserId INT NULL,
                ApprovedAt DATETIME2 NOT NULL,
                UpdatedAt DATETIME2 NOT NULL,
                CONSTRAINT FK_IhmCheckpointRecommendations_IhmCheckpoints_IhmCheckpointId
                    FOREIGN KEY (IhmCheckpointId) REFERENCES dbo.IhmCheckpoints(Id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX UX_IhmCheckpointRecommendations_IhmCheckpointId
                ON dbo.IhmCheckpointRecommendations(IhmCheckpointId);
            CREATE INDEX IX_IhmCheckpointRecommendations_SurveyJobId
                ON dbo.IhmCheckpointRecommendations(SurveyJobId);
        END

        IF OBJECT_ID('dbo.IhmReportSummaries', 'U') IS NULL
        BEGIN
            CREATE TABLE dbo.IhmReportSummaries
            (
                Id INT IDENTITY(1,1) NOT NULL
                    CONSTRAINT PK_IhmReportSummaries PRIMARY KEY,
                SurveyJobId INT NOT NULL,
                KeyFindings NVARCHAR(MAX) NULL,
                Recommendations NVARCHAR(MAX) NULL,
                PendingActions NVARCHAR(MAX) NULL,
                GeneratedDraftJson NVARCHAR(MAX) NULL,
                Source NVARCHAR(20) NOT NULL CONSTRAINT DF_IhmReportSummaries_Source DEFAULT 'manual',
                IsAiAssisted BIT NOT NULL CONSTRAINT DF_IhmReportSummaries_IsAiAssisted DEFAULT 0,
                Model NVARCHAR(100) NULL,
                GeneratedAt DATETIME2 NULL,
                GeneratedByUserId INT NULL,
                UpdatedAt DATETIME2 NOT NULL,
                UpdatedByUserId INT NULL
            );
            CREATE UNIQUE INDEX UX_IhmReportSummaries_SurveyJobId
                ON dbo.IhmReportSummaries(SurveyJobId);
        END

        IF OBJECT_ID('dbo.IhmCheckpointSubmissions', 'U') IS NULL
        BEGIN
            CREATE TABLE dbo.IhmCheckpointSubmissions
            (
                Id INT IDENTITY(1,1) NOT NULL
                    CONSTRAINT PK_IhmCheckpointSubmissions PRIMARY KEY,
                SurveyJobId INT NOT NULL,
                IhmCheckpointId INT NOT NULL,
                SurveyorUserId INT NOT NULL,
                DataJson NVARCHAR(MAX) NOT NULL,
                DataHash NVARCHAR(MAX) NOT NULL,
                Status NVARCHAR(MAX) NOT NULL,
                SubmittedAt DATETIME2 NOT NULL,
                ReviewedByUserId INT NULL,
                ReviewedAt DATETIME2 NULL,
                ReviewNotes NVARCHAR(MAX) NULL,
                CONSTRAINT FK_IhmCheckpointSubmissions_IhmCheckpoints_IhmCheckpointId
                    FOREIGN KEY (IhmCheckpointId)
                    REFERENCES dbo.IhmCheckpoints(Id) ON DELETE CASCADE,
                CONSTRAINT FK_IhmCheckpointSubmissions_SurveyJobs_SurveyJobId
                    FOREIGN KEY (SurveyJobId)
                    REFERENCES dbo.SurveyJobs(Id)
            );
            CREATE UNIQUE INDEX
                IX_IhmCheckpointSubmissions_IhmCheckpointId_SurveyorUserId
                ON dbo.IhmCheckpointSubmissions(IhmCheckpointId, SurveyorUserId);
            CREATE INDEX IX_IhmCheckpointSubmissions_SurveyJobId
                ON dbo.IhmCheckpointSubmissions(SurveyJobId);
        END

        IF OBJECT_ID('dbo.UserNotifications', 'U') IS NULL
        BEGIN
            CREATE TABLE dbo.UserNotifications
            (
                Id INT IDENTITY(1,1) NOT NULL
                    CONSTRAINT PK_UserNotifications PRIMARY KEY,
                UserId INT NOT NULL,
                Type NVARCHAR(50) NOT NULL,
                Title NVARCHAR(200) NOT NULL,
                Message NVARCHAR(1000) NOT NULL,
                SurveyJobId INT NULL,
                IsRead BIT NOT NULL
                    CONSTRAINT DF_UserNotifications_IsRead DEFAULT 0,
                CreatedAt DATETIME2 NOT NULL,
                ReadAt DATETIME2 NULL
            );
            CREATE INDEX IX_UserNotifications_UserId_IsRead_CreatedAt
                ON dbo.UserNotifications(UserId, IsRead, CreatedAt DESC);
        END

        IF OBJECT_ID('dbo.ReportAssignments', 'U') IS NULL
        BEGIN
            CREATE TABLE dbo.ReportAssignments
            (
                Id INT IDENTITY(1,1) NOT NULL
                    CONSTRAINT PK_ReportAssignments PRIMARY KEY,
                ReportType NVARCHAR(40) NOT NULL,
                ReportId INT NOT NULL,
                SurveyJobId INT NULL,
                ClientUserId INT NOT NULL,
                AssignedByUserId INT NOT NULL,
                AssignedAt DATETIME2 NOT NULL,
                IsActive BIT NOT NULL,
                RevokedAt DATETIME2 NULL,
                RevokedByUserId INT NULL,
                CONSTRAINT FK_ReportAssignments_users_AssignedByUserId
                    FOREIGN KEY (AssignedByUserId) REFERENCES dbo.users(Id),
                CONSTRAINT FK_ReportAssignments_users_ClientUserId
                    FOREIGN KEY (ClientUserId) REFERENCES dbo.users(Id),
                CONSTRAINT FK_ReportAssignments_users_RevokedByUserId
                    FOREIGN KEY (RevokedByUserId) REFERENCES dbo.users(Id)
            );
        END

        IF OBJECT_ID('dbo.ReportAssignments', 'U') IS NOT NULL
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE name = 'IX_ReportAssignments_AssignedByUserId'
                  AND object_id = OBJECT_ID('dbo.ReportAssignments'))
            BEGIN
                CREATE INDEX IX_ReportAssignments_AssignedByUserId
                    ON dbo.ReportAssignments(AssignedByUserId);
            END

            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE name = 'IX_ReportAssignments_ClientUserId'
                  AND object_id = OBJECT_ID('dbo.ReportAssignments'))
            BEGIN
                CREATE INDEX IX_ReportAssignments_ClientUserId
                    ON dbo.ReportAssignments(ClientUserId);
            END

            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE name = 'IX_ReportAssignments_RevokedByUserId'
                  AND object_id = OBJECT_ID('dbo.ReportAssignments'))
            BEGIN
                CREATE INDEX IX_ReportAssignments_RevokedByUserId
                    ON dbo.ReportAssignments(RevokedByUserId);
            END

            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE name = 'IX_ReportAssignments_ReportType_ReportId_ClientUserId_IsActive'
                  AND object_id = OBJECT_ID('dbo.ReportAssignments'))
            BEGIN
                CREATE INDEX IX_ReportAssignments_ReportType_ReportId_ClientUserId_IsActive
                    ON dbo.ReportAssignments(ReportType, ReportId, ClientUserId, IsActive);
            END

            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE name = 'IX_ReportAssignments_ReportType_ReportId_ClientUserId'
                  AND object_id = OBJECT_ID('dbo.ReportAssignments'))
            BEGIN
                CREATE UNIQUE INDEX IX_ReportAssignments_ReportType_ReportId_ClientUserId
                    ON dbo.ReportAssignments(ReportType, ReportId, ClientUserId)
                    WHERE IsActive = 1;
            END
        END

        IF OBJECT_ID('dbo.IhmImageMarkers', 'U') IS NOT NULL
        BEGIN
            IF COL_LENGTH('dbo.IhmImageMarkers', 'Source') IS NULL
            BEGIN
                ALTER TABLE dbo.IhmImageMarkers
                    ADD [Source] NVARCHAR(100) NULL;
            END

            IF COL_LENGTH('dbo.IhmImageMarkers', 'SuppressRender') IS NULL
            BEGIN
                ALTER TABLE dbo.IhmImageMarkers
                    ADD [SuppressRender] BIT NOT NULL
                        CONSTRAINT DF_IhmImageMarkers_SuppressRender DEFAULT (0)
                        WITH VALUES;
            END

            IF COL_LENGTH('dbo.IhmImageMarkers', 'IsManualForExistingImage') IS NULL
            BEGIN
                ALTER TABLE dbo.IhmImageMarkers
                    ADD [IsManualForExistingImage] BIT NOT NULL
                        CONSTRAINT DF_IhmImageMarkers_IsManualForExistingImage DEFAULT (0)
                        WITH VALUES;
            END
        END
        """);
}

// ------------------------------------------------------
// 7) Middleware pipeline
// ------------------------------------------------------
app.UseSwagger();
app.UseSwaggerUI();

// Redirect root ("/") to swagger
app.MapGet("/", context =>
{
    context.Response.Redirect("/swagger/index.html");
    return Task.CompletedTask;
});

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseRouting();

// CORS BEFORE auth
app.UseCors("AllowAll");
app.UseStaticFiles();

app.UseSession();

app.UseAuthentication();

app.UseAuthorization();

app.MapControllers();

app.Run();
