using Blog.Core.Domain;
using Blog.Core.Interfaces;
using Blog.Infrastructure.Data;
using Blog.Infrastructure.Data.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace Blog.Infrastructure;

public static class InfrastructureServiceExtensions
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, string connectionString)
    {
        var context = new DapperContext(connectionString);
        services.AddSingleton(context);
        services.AddSingleton(sp => new DatabaseBootstrapper(connectionString, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DatabaseBootstrapper>>()));
        services.AddSingleton<MigrationService>();
        services.AddSingleton<SiteTaxonomyAdoption>();   // self-hosted only: one shared set of categories, tags and series (startup)
        services.AddSingleton<BackupDataStore>();

        services.AddScoped<IPostRepository, PostRepository>();
        services.AddScoped<IPageRepository, PageRepository>();
        services.AddScoped<ICategoryRepository, CategoryRepository>();
        services.AddScoped<ITagRepository, TagRepository>();
        services.AddScoped<ISeriesRepository, SeriesRepository>();
        services.AddScoped<ICommentRepository, CommentRepository>();
        services.AddScoped<IMediaRepository, MediaRepository>();
        services.AddScoped<IReferenceDataRepository, ReferenceDataRepository>();
        services.AddScoped<INewsletterRepository, NewsletterRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<ISettingRepository, SettingRepository>();
        services.AddScoped<IRevisionRepository, RevisionRepository>();
        services.AddScoped<ICustomThemeSettingRepository, CustomThemeSettingRepository>();
        services.AddScoped<IRoleRepository, RoleRepository>();
        services.AddScoped<IMemberRepository, MemberRepository>();
        services.AddScoped<IPageViewRepository, PageViewRepository>();
        services.AddScoped<IRedirectRepository, RedirectRepository>();
        services.AddScoped<IAuditRepository, AuditRepository>();
        services.AddScoped<IErrorLogRepository, ErrorLogRepository>();
        services.AddScoped<IImportJobRepository, ImportJobRepository>();
        services.AddScoped<IIpFirewallRepository, IpFirewallRepository>();
        services.AddScoped<IContentHealthRepository, ContentHealthRepository>();
        services.AddScoped<ILinkAuditRepository, LinkAuditRepository>();
        services.AddScoped<ILinkSuggestionRepository, LinkSuggestionRepository>();
        services.AddScoped<ICrawlerVisitRepository, CrawlerVisitRepository>();
        services.AddScoped<IJobRunRepository, JobRunRepository>();
        services.AddScoped<Blog.Core.Services.Export.IExportSource, ExportRepository>();
        services.AddScoped<IExportPushRepository, ExportPushRepository>();   // direct push runs (ADR-0029)
        services.AddScoped<IFormRepository, FormRepository>();               // contact forms (ADR-0030)
        services.AddScoped<IPasswordResetRepository, PasswordResetRepository>();
        services.AddScoped<IEndedSessionRepository, EndedSessionRepository>();
        services.AddScoped<IScheduledScriptRepository, ScheduledScriptRepository>();   // Admin → Scheduled scripts (ADR-0039)
        services.AddScoped<IApiKeyRepository, ApiKeyRepository>();   // Profile → API keys
        services.AddScoped<IPostNoteRepository, PostNoteRepository>();   // notes on a post, Desk only
        services.AddScoped<IGoalCountRepository, GoalCountRepository>();   // Admin → Analytics → Goals
        services.AddScoped<ISearchPerformanceRepository, SearchPerformanceRepository>();
        services.AddScoped<IWebhookRepository, WebhookRepository>();
        services.AddScoped<IMenuRepository, MenuRepository>();
        services.AddScoped<Blog.Core.Services.AuthService>();
        services.AddScoped<ApplicationDbSeeder>();

        // Register Dapper Type Handlers
        Dapper.SqlMapper.AddTypeHandler(new SqlGuidHandler());
        Dapper.SqlMapper.AddTypeHandler(new PostStatusTypeHandler());

        return services;
    }
}

public class SqlGuidHandler : Dapper.SqlMapper.TypeHandler<Guid>
{
    public override void SetValue(System.Data.IDbDataParameter parameter, Guid value)
    {
        parameter.Value = value;
    }

    public override Guid Parse(object value)
    {
        if (value is Guid guid) return guid;
        if (value is int intValue)
        {
            // Map integer ID to a predictable Guid: {00000000-0000-0000-0000-XXXXXXXXXXXX}
            byte[] bytes = new byte[16];
            BitConverter.GetBytes(intValue).CopyTo(bytes, 0);
            return new Guid(bytes);
        }
        if (value is string str && Guid.TryParse(str, out var parsedGuid)) return parsedGuid;

        return Guid.Empty;
    }
}

public class PostStatusTypeHandler : Dapper.SqlMapper.TypeHandler<PostStatus>
{
    public override void SetValue(System.Data.IDbDataParameter parameter, PostStatus value)
    {
        parameter.Value = value.ToString();
    }

    public override PostStatus Parse(object value)
    {
        if (value is string str && Enum.TryParse<PostStatus>(str, ignoreCase: true, out var result))
            return result;
        if (value is int intVal && Enum.IsDefined(typeof(PostStatus), intVal))
            return (PostStatus)intVal;
        return PostStatus.Draft;
    }
}
