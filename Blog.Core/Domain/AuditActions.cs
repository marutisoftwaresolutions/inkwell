namespace Blog.Core.Domain;

/// <summary>
/// Canonical action strings for the audit log. Format: EntityType.Verb.
/// Always use these constants — never free-form strings — so the filter dropdown works.
/// </summary>
public static class AuditActions
{
    // Posts
    public const string PostCreated    = "Post.Created";
    public const string PostUpdated    = "Post.Updated";
    public const string PostPublished  = "Post.Published";
    public const string PostUnpublished = "Post.Unpublished";
    public const string PostScheduled  = "Post.Scheduled";
    public const string PostSubmittedForReview = "Post.SubmittedForReview";
    public const string PostChangesRequested   = "Post.ChangesRequested";
    public const string PostApproved           = "Post.Approved";
    public const string PostDeleted    = "Post.Deleted";
    public const string PostTrashed    = "Post.Trashed";
    public const string PostRestored   = "Post.Restored";
    /// <summary>A draft copy of a post was made (the entry names the copy and the original).</summary>
    public const string PostDuplicated = "Post.Duplicated";
    public const string PostNoteAdded    = "Post.NoteAdded";
    public const string PostNoteResolved = "Post.NoteResolved";

    /// <summary>Content put back from a stored revision (payload names the revision number).</summary>
    public const string PostRevisionRestored = "Post.RevisionRestored";

    // Pages
    public const string PageCreated    = "Page.Created";
    /// <summary>A draft copy of a page was made.</summary>
    public const string PageDuplicated = "Page.Duplicated";
    public const string PageUpdated    = "Page.Updated";
    public const string PageDeleted    = "Page.Deleted";
    public const string PageRevisionRestored = "Page.RevisionRestored";

    // Comments
    public const string CommentApproved = "Comment.Approved";
    public const string CommentRejected = "Comment.Rejected";
    public const string CommentDeleted  = "Comment.Deleted";
    /// <summary>Deleted as spam by a moderator; the posting address was reported to the firewall.</summary>
    public const string CommentMarkedSpam = "Comment.MarkedSpam";
    /// <summary>A moderator replied from the Desk (the reply is a published comment by that user).</summary>
    public const string CommentReplied    = "Comment.Replied";

    // Media
    public const string MediaUploaded = "Media.Uploaded";
    public const string MediaDeleted  = "Media.Deleted";
    public const string MediaUpdated  = "Media.Updated";

    // Users
    public const string UserInvited      = "User.Invited";
    public const string UserDeleted      = "User.Deleted";
    public const string UserRoleChanged  = "User.RoleChanged";
    public const string RoleDefaultsRestored = "Role.DefaultsRestored";
    public const string UserToggled      = "User.ActiveToggled";
    public const string UserProfileUpdated = "User.ProfileUpdated";

    // Auth
    public const string AuthLoggedIn    = "Auth.LoggedIn";
    public const string AuthLoggedOut   = "Auth.LoggedOut";
    public const string AuthLoginFailed = "Auth.LoginFailed";

    // Two-factor sign-in (ADR-0021)
    public const string TwoFactorEnabled                  = "User.TwoFactorEnabled";
    public const string TwoFactorDisabled                 = "User.TwoFactorDisabled";
    public const string TwoFactorReset                    = "User.TwoFactorReset";
    public const string TwoFactorRecoveryCodesRegenerated = "User.RecoveryCodesRegenerated";
    public const string TwoFactorRecoveryCodeUsed         = "User.RecoveryCodeUsed";
    public const string TwoFactorFailed                   = "Auth.TwoFactorFailed";
    /// <summary>A reset link was issued for an existing account (never logged for unknown addresses).</summary>
    public const string AuthPasswordResetRequested = "Auth.PasswordResetRequested";
    /// <summary>A password was changed through a reset link.</summary>
    public const string AuthPasswordReset = "Auth.PasswordReset";
    /// <summary>A signed-in user changed their own password on the Profile page, after giving the current one.</summary>
    public const string AuthPasswordChanged = "Auth.PasswordChanged";

    // Settings
    public const string SettingsUpdated = "Settings.Updated";
    /// <summary>Maintenance mode was switched on: readers see the holding page.</summary>
    public const string SettingsMaintenanceOn  = "Settings.MaintenanceModeOn";
    public const string SettingsMaintenanceOff = "Settings.MaintenanceModeOff";
    /// <summary>The site's custom code or CSS changed (the entry carries the text before and after).</summary>
    public const string SettingsSiteCodeChanged = "Settings.SiteCodeChanged";
    /// <summary>A Search Console property was connected (payload names the property and service account, never the key).</summary>
    public const string SettingsSearchConsoleConnected    = "Settings.SearchConsoleConnected";
    public const string SettingsSearchConsoleDisconnected = "Settings.SearchConsoleDisconnected";

    // Theme
    public const string ThemeUpdated      = "Theme.Updated";
    public const string ThemePresetApplied = "Theme.PresetApplied";
    public const string ThemeLayoutApplied = "Theme.LayoutApplied";

    // Taxonomy
    public const string CategoryCreated = "Category.Created";
    public const string CategoryDeleted = "Category.Deleted";
    public const string CategoryMoved   = "Category.Moved";
    public const string CategoryUpdated = "Category.Updated";

    // Analytics goals
    public const string GoalAdded   = "Goal.Added";
    public const string GoalDeleted = "Goal.Deleted";
    public const string TagCreated      = "Tag.Created";
    public const string TagDeleted      = "Tag.Deleted";
    public const string TagUpdated      = "Tag.Updated";
    public const string SeriesCreated      = "Series.Created";
    public const string SeriesUpdated      = "Series.Updated";
    public const string SeriesDeleted      = "Series.Deleted";
    public const string SeriesPostsUpdated = "Series.PostsUpdated";

    // Newsletter / Subscribers
    public const string NewsletterSent      = "Newsletter.Sent";
    public const string NewsletterDrafted   = "Newsletter.Drafted";
    public const string NewsletterUpdated   = "Newsletter.Updated";
    public const string NewsletterDeleted   = "Newsletter.Deleted";
    public const string NewsletterQueued    = "Newsletter.Queued";
    public const string NewsletterCancelled = "Newsletter.Cancelled";
    public const string NewsletterTestSent  = "Newsletter.TestSent";
    public const string NewsletterWelcomeUpdated = "Newsletter.WelcomeUpdated";
    public const string SubscriberDeleted   = "Subscriber.Deleted";
    public const string SubscriberExported  = "Subscriber.Exported";
    public const string SubscriberImported  = "Subscriber.Imported";

    // Import (WordPress / Ghost migration)
    public const string ImportStarted   = "Import.Started";
    public const string ImportCompleted = "Import.Completed";
    public const string ImportCancelled = "Import.Cancelled";
    public const string ImportUndone    = "Import.Undone";    // the content an import created was removed
    public const string ImportDeleted   = "Import.Deleted";   // the import record (and its uploaded file) was removed; content kept

    // Security / IP firewall
    public const string SecurityIpBlocked       = "Security.IpBlocked";
    public const string SecurityIpUnblocked     = "Security.IpUnblocked";
    public const string SecurityIpAllowed       = "Security.IpAllowed";
    public const string SecurityRuleDeleted     = "Security.RuleDeleted";
    public const string SecuritySettingsUpdated = "Security.SettingsUpdated";

    // Redirects
    public const string RedirectCreated = "Redirect.Created";
    public const string RedirectUpdated = "Redirect.Updated";
    public const string RedirectDeleted = "Redirect.Deleted";

    // Webhooks
    public const string WebhookCreated     = "Webhook.Created";
    public const string WebhookUpdated     = "Webhook.Updated";
    public const string WebhookDeleted     = "Webhook.Deleted";
    public const string WebhookRedelivered = "Webhook.Redelivered";
    public const string WebhookTested      = "Webhook.Tested";

    // Navigation menus (a menu is saved as a whole; Deleted = saved empty, back to the theme default)
    public const string MenuCreated = "Menu.Created";
    public const string MenuUpdated = "Menu.Updated";
    public const string MenuDeleted = "Menu.Deleted";

    // Backups (Created is logged by the job, on behalf of the admin who queued it)
    public const string BackupRequested  = "Backup.Requested";
    public const string BackupCreated    = "Backup.Created";
    public const string BackupDownloaded = "Backup.Downloaded";
    public const string BackupDeleted    = "Backup.Deleted";
    public const string BackupChecked    = "Backup.Checked";
    public const string BackupRestored   = "Backup.Restored";

    // Content export to WordPress / Ghost (target, options and counts only; never content or credentials)
    public const string ExportStarted   = "Export.Started";
    public const string ExportCompleted = "Export.Completed";
    public const string ExportFailed    = "Export.Failed";

    // Direct push to WordPress / Ghost (ADR-0029): target, site, options, policy and counts; never the credential
    public const string ExportPushStarted   = "Export.PushStarted";
    public const string ExportPushed        = "Export.Pushed";
    public const string ExportPushPaused    = "Export.PushPaused";
    public const string ExportPushResumed   = "Export.PushResumed";
    public const string ExportPushCancelled = "Export.PushCancelled";

    // Contact forms (ADR-0030). A visitor's submission is not an admin write and is not audited.
    public const string FormCreated            = "Form.Created";
    public const string FormUpdated            = "Form.Updated";
    public const string FormDeleted            = "Form.Deleted";
    public const string FormSubmissionDeleted  = "FormSubmission.Deleted";
    public const string FormSubmissionExported = "FormSubmission.Exported";

    // Scheduled scripts (ADR-0039): schedule rows and every run, manual or timed; never the script text
    public const string ScheduledScriptCreated  = "ScheduledScript.Created";
    public const string ScheduledScriptUpdated  = "ScheduledScript.Updated";
    public const string ScheduledScriptDeleted  = "ScheduledScript.Deleted";
    public const string ScheduledScriptEnabled  = "ScheduledScript.Enabled";
    public const string ScheduledScriptDisabled = "ScheduledScript.Disabled";
    public const string ScheduledScriptRan      = "ScheduledScript.Ran";
    public const string ScheduledScriptFailed   = "ScheduledScript.Failed";

    // "Sign out everywhere" on the security page
    public const string AuthSessionsEnded = "Auth.SessionsEnded";

    // API keys, Profile → API keys
    public const string ApiKeyCreated = "ApiKey.Created";
    public const string ApiKeyRevoked = "ApiKey.Revoked";

    // Built-in job controls from Admin → Dashboard (ADR-0040)
    public const string JobPaused          = "Job.Paused";
    public const string JobResumed         = "Job.Resumed";
    public const string JobIntervalChanged = "Job.IntervalChanged";
    public const string JobRunNow          = "Job.RunNow";
}
