using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

public class IPRODbContext : DbContext
{
    public IPRODbContext(DbContextOptions<IPRODbContext> options) : base(options) { }

    public DbSet<AgentUser> AgentUsers => Set<AgentUser>();
    public DbSet<AgentWebsite> AgentWebsites => Set<AgentWebsite>();
    public DbSet<AgentDomain> AgentDomains => Set<AgentDomain>();
    public DbSet<DomainCleanup> DomainCleanups => Set<DomainCleanup>();   // 592
    public DbSet<DomainClaimToken> DomainClaimTokens => Set<DomainClaimToken>();   // 592
    public DbSet<WebsiteTemplate> WebsiteTemplates => Set<WebsiteTemplate>();
    public DbSet<WebsitePage> WebsitePages => Set<WebsitePage>();
    public DbSet<WebsiteContentBlock> WebsiteContentBlocks => Set<WebsiteContentBlock>();
    public DbSet<WebsiteMediaAsset> WebsiteMediaAssets => Set<WebsiteMediaAsset>();
    public DbSet<WebsiteBuilderImport> WebsiteBuilderImports => Set<WebsiteBuilderImport>();
    public DbSet<WebsiteBuilderHandover> WebsiteBuilderHandovers => Set<WebsiteBuilderHandover>();
    // 585: the builder for customers (Beta).
    public DbSet<AgentBuilderBeta> AgentBuilderBetas => Set<AgentBuilderBeta>();
    public DbSet<WebsiteBuilderSession> WebsiteBuilderSessions => Set<WebsiteBuilderSession>();
    public DbSet<BuilderTenantErasure> BuilderTenantErasures => Set<BuilderTenantErasure>();
    public DbSet<GoogleRevocation> GoogleRevocations => Set<GoogleRevocation>();
    public DbSet<StripeDeauthorization> StripeDeauthorizations => Set<StripeDeauthorization>();
    public DbSet<ContactEmailSuppression> ContactEmailSuppressions => Set<ContactEmailSuppression>();
    public DbSet<WebsiteStarterPage> WebsiteStarterPages => Set<WebsiteStarterPage>();
    public DbSet<WebsiteStarterBlock> WebsiteStarterBlocks => Set<WebsiteStarterBlock>();
    public DbSet<WebsiteStarterArticle> WebsiteStarterArticles => Set<WebsiteStarterArticle>();
    public DbSet<WebsiteLead> WebsiteLeads => Set<WebsiteLead>();
    public DbSet<WebsiteSpamAttempt> WebsiteSpamAttempts => Set<WebsiteSpamAttempt>();
    public DbSet<WebsitePageView> WebsitePageViews => Set<WebsitePageView>();
    public DbSet<Client> Clients => Set<Client>();
    public DbSet<ClientCategory> ClientCategories => Set<ClientCategory>();
    public DbSet<ClientComment> ClientComments => Set<ClientComment>();
    public DbSet<ClientFollowUp> ClientFollowUps => Set<ClientFollowUp>();
    public DbSet<AgentDailyInsight> AgentDailyInsights => Set<AgentDailyInsight>();
    public DbSet<AiUsageDailyLog> AiUsageDailyLogs => Set<AiUsageDailyLog>();
    public DbSet<AiBillingSettings> AiBillingSettings => Set<AiBillingSettings>();
    public DbSet<Billing> Billings => Set<Billing>();
    public DbSet<BillingRule> BillingRules => Set<BillingRule>();
    public DbSet<PackageFeature> PackageFeatures => Set<PackageFeature>();
    public DbSet<ProvinceTaxRate> ProvinceTaxRates => Set<ProvinceTaxRate>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<NumberSequence> NumberSequences => Set<NumberSequence>();
    // 583: wrong passwords typed with a name that is no account (SignInLockout).
    public DbSet<SignInNameLock> SignInNameLocks => Set<SignInNameLock>();
    // 804: sessions that were signed out (EndedSessions).
    public DbSet<EndedSession> EndedSessions => Set<EndedSession>();
    // 593: two-step sign-in (TwoStepStore).
    public DbSet<TwoStepSignIn> TwoStepSignIns => Set<TwoStepSignIn>();
    public DbSet<TwoStepRecoveryCode> TwoStepRecoveryCodes => Set<TwoStepRecoveryCode>();
    public DbSet<TwoStepRequirement> TwoStepRequirements => Set<TwoStepRequirement>();
    public DbSet<TwoStepSetupCode> TwoStepSetupCodes => Set<TwoStepSetupCode>();
    public DbSet<AgentFollowUpReminder> AgentFollowUpReminders => Set<AgentFollowUpReminder>();
    // 661: the professional's Google review link and switch, and each request a client was sent.
    public DbSet<AgentGoogleReviewSettings> AgentGoogleReviewSettings => Set<AgentGoogleReviewSettings>();
    public DbSet<ClientGoogleReviewRequest> ClientGoogleReviewRequests => Set<ClientGoogleReviewRequest>();
    // 646: a professional who keeps their own website.
    public DbSet<AgentOwnWebsite> AgentOwnWebsites => Set<AgentOwnWebsite>();
    public DbSet<EmailSignupConfirmation> EmailSignupConfirmations => Set<EmailSignupConfirmation>();
    public DbSet<AiAdviserDailyUsage> AiAdviserDailyUsages => Set<AiAdviserDailyUsage>();
    // 683 (W01-02, W03-01): emails of one kind sent to an adviser's account lately.
    public DbSet<AdviserSendAllowance> AdviserSendAllowances => Set<AdviserSendAllowance>();
    // 683 (W01-03): a welcome email owed to a sign-up whose subscription has not started yet.
    public DbSet<PendingSignupWelcome> PendingSignupWelcomes => Set<PendingSignupWelcome>();
    // 523 (slice 3): the adviser's invoice-reminder schedule, and the stages sent per invoice.
    public DbSet<ClientInvoiceReminderSettings> ClientInvoiceReminderSettings => Set<ClientInvoiceReminderSettings>();
    public DbSet<ClientInvoiceReminderSend> ClientInvoiceReminderSends => Set<ClientInvoiceReminderSend>();
    // 527: the adviser's payment processors, and the payments they report on invoices.
    public DbSet<AgentPaymentConnection> AgentPaymentConnections => Set<AgentPaymentConnection>();
    public DbSet<ClientInvoicePayment> ClientInvoicePayments => Set<ClientInvoicePayment>();
    public DbSet<AgentPaymentMethod> AgentPaymentMethods => Set<AgentPaymentMethod>();   // 527: the links and the e-Transfer email the adviser entered
    public DbSet<ClientRecycleBinItem> ClientRecycleBinItems => Set<ClientRecycleBinItem>();
    public DbSet<TeamMember> TeamMembers => Set<TeamMember>();
    public DbSet<InvoiceLineItem> InvoiceLineItems => Set<InvoiceLineItem>();
    public DbSet<SubscriptionChange> SubscriptionChanges => Set<SubscriptionChange>();
    public DbSet<NewsLetter> NewsLetters => Set<NewsLetter>();
    public DbSet<NewsLetterArticle> NewsLetterArticles => Set<NewsLetterArticle>();
    public DbSet<NewsLetterSend> NewsLetterSends => Set<NewsLetterSend>();
    public DbSet<NewsLetterRecipient> NewsLetterRecipients => Set<NewsLetterRecipient>();
    public DbSet<NewsLetterTemplate> NewsLetterTemplates => Set<NewsLetterTemplate>();
    public DbSet<DripCampaign> DripCampaigns => Set<DripCampaign>();
    public DbSet<DripCampaignStep> DripCampaignSteps => Set<DripCampaignStep>();
    public DbSet<DripCampaignEnrollment> DripCampaignEnrollments => Set<DripCampaignEnrollment>();
    public DbSet<DripCampaignStepSend> DripCampaignStepSends => Set<DripCampaignStepSend>();
    public DbSet<Article> Articles => Set<Article>();
    public DbSet<DidYouKnowEmailQueueItem> DidYouKnowEmailQueueItems => Set<DidYouKnowEmailQueueItem>();
    public DbSet<BillingCancellationClaim> BillingCancellationClaims => Set<BillingCancellationClaim>();
    public DbSet<TestimonialSubmission> TestimonialSubmissions => Set<TestimonialSubmission>();
    public DbSet<OperateLog> OperateLogs => Set<OperateLog>();
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<AdminAuditLogEntry> AdminAuditLogEntries => Set<AdminAuditLogEntry>();
    public DbSet<SupportTicket> SupportTickets => Set<SupportTicket>();
    public DbSet<SupportTicketMessage> SupportTicketMessages => Set<SupportTicketMessage>();
    public DbSet<PromotionCode> PromotionCodes => Set<PromotionCode>();
    public DbSet<PromotionCodeRedemption> PromotionCodeRedemptions => Set<PromotionCodeRedemption>();
    public DbSet<PromotionCodePeriodLimit> PromotionCodePeriodLimits => Set<PromotionCodePeriodLimit>();
    public DbSet<PlatformPageView> PlatformPageViews => Set<PlatformPageView>();
    public DbSet<PlatformSignupOrigin> PlatformSignupOrigins => Set<PlatformSignupOrigin>();
    public DbSet<BillingCompanyProfile> BillingCompanyProfiles => Set<BillingCompanyProfile>();
    // 532: Refer a Friend -- the program's settings, one code per adviser, the ledger, and the gift plans.
    public DbSet<ReferralProgramSettings> ReferralProgramSettings => Set<ReferralProgramSettings>();
    public DbSet<ReferralCode> ReferralCodes => Set<ReferralCode>();
    public DbSet<Referral> Referrals => Set<Referral>();
    public DbSet<ReferralPayPalPlan> ReferralPayPalPlans => Set<ReferralPayPalPlan>();
    public DbSet<TrialInviteCode> TrialInviteCodes => Set<TrialInviteCode>();
    public DbSet<TrialInviteCodeRedemption> TrialInviteCodeRedemptions => Set<TrialInviteCodeRedemption>();
    public DbSet<TrialSettings> TrialSettings => Set<TrialSettings>();
    public DbSet<ClientInvoice> ClientInvoices => Set<ClientInvoice>();
    public DbSet<ClientInvoiceLineItem> ClientInvoiceLineItems => Set<ClientInvoiceLineItem>();
    public DbSet<ClientInvoiceEmail> ClientInvoiceEmails => Set<ClientInvoiceEmail>();
    public DbSet<RecurringInvoiceSchedule> RecurringInvoiceSchedules => Set<RecurringInvoiceSchedule>();
    public DbSet<RecurringInvoiceLineItem> RecurringInvoiceLineItems => Set<RecurringInvoiceLineItem>();
    public DbSet<PortalMessage> PortalMessages => Set<PortalMessage>();
    public DbSet<PortalDocument> PortalDocuments => Set<PortalDocument>();
    public DbSet<PortalAppointmentRequest> PortalAppointmentRequests => Set<PortalAppointmentRequest>();
    public DbSet<ClientDocumentRequest> ClientDocumentRequests => Set<ClientDocumentRequest>();   // 660
    public DbSet<ClientDocumentRequestItem> ClientDocumentRequestItems => Set<ClientDocumentRequestItem>();
    public DbSet<DocumentRequestTemplate> DocumentRequestTemplates => Set<DocumentRequestTemplate>();
    public DbSet<BookingSettings> BookingSettings => Set<BookingSettings>();   // 658
    public DbSet<CalendarLink> CalendarLinks => Set<CalendarLink>();   // 774
    public DbSet<StockPicture> StockPictures => Set<StockPicture>();   // 780
    public DbSet<FirstPagesDraft> FirstPagesDrafts => Set<FirstPagesDraft>();   // 730
    public DbSet<MeetingType> MeetingTypes => Set<MeetingType>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<GoogleCalendarConnection> GoogleCalendarConnections => Set<GoogleCalendarConnection>();
    public DbSet<ExternalCalendarEvent> ExternalCalendarEvents => Set<ExternalCalendarEvent>();
    // 632: which Google account the follow-ups were written to (AgentGoogleCalendarAccount).
    public DbSet<AgentGoogleCalendarAccount> AgentGoogleCalendarAccounts => Set<AgentGoogleCalendarAccount>();
    // TODO 748 (X05-06): events iPro still owes Google a delete for (GoogleCalendarPendingDelete).
    public DbSet<GoogleCalendarPendingDelete> GoogleCalendarPendingDeletes => Set<GoogleCalendarPendingDelete>();
    public DbSet<ClientLifeEvent> ClientLifeEvents => Set<ClientLifeEvent>();
    public DbSet<AgentDocument> AgentDocuments => Set<AgentDocument>();
    public DbSet<SocialPostDraft> SocialPostDrafts => Set<SocialPostDraft>();
    public DbSet<ECard> ECards => Set<ECard>();
    public DbSet<ECardRecipient> ECardRecipients => Set<ECardRecipient>();
    public DbSet<ELetter> ELetters => Set<ELetter>();
    public DbSet<ELetterRecipient> ELetterRecipients => Set<ELetterRecipient>();
    public DbSet<ECardDesign> ECardDesigns => Set<ECardDesign>();
    public DbSet<ELetterTemplate> ELetterTemplates => Set<ELetterTemplate>();
    public DbSet<PollSurvey> PollSurveys => Set<PollSurvey>();
    public DbSet<PollQuestion> PollQuestions => Set<PollQuestion>();
    public DbSet<PollOption> PollOptions => Set<PollOption>();
    public DbSet<PollSend> PollSends => Set<PollSend>();
    public DbSet<PollRecipient> PollRecipients => Set<PollRecipient>();
    public DbSet<PollAnswer> PollAnswers => Set<PollAnswer>();
    public DbSet<WebsiteForm> WebsiteForms => Set<WebsiteForm>();
    public DbSet<WebsiteFormField> WebsiteFormFields => Set<WebsiteFormField>();
    public DbSet<WebsiteFormFieldOption> WebsiteFormFieldOptions => Set<WebsiteFormFieldOption>();
    public DbSet<WebsiteFormSubmissionAnswer> WebsiteFormSubmissionAnswers => Set<WebsiteFormSubmissionAnswer>();
    public DbSet<WebsiteStarterForm> WebsiteStarterForms => Set<WebsiteStarterForm>();
    public DbSet<SeededItem> SeededItems => Set<SeededItem>();
    public DbSet<WebsiteStarterFormField> WebsiteStarterFormFields => Set<WebsiteStarterFormField>();
    public DbSet<WebsiteStarterFormFieldOption> WebsiteStarterFormFieldOptions => Set<WebsiteStarterFormFieldOption>();
    public DbSet<PayPalSaleReversal> PayPalSaleReversals => Set<PayPalSaleReversal>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // AgentUser
        modelBuilder.Entity<AgentUser>(e =>
        {
            e.HasIndex(u => u.UserName).IsUnique();
            e.HasIndex(u => u.Email).IsUnique();
            e.HasIndex(u => u.DomainName).IsUnique();
            e.Property(u => u.UserName).HasMaxLength(100).IsRequired();
            e.Property(u => u.Email).HasMaxLength(200).IsRequired();
            e.Property(u => u.FirstName).HasMaxLength(80).IsRequired();
            e.Property(u => u.LastName).HasMaxLength(80).IsRequired();
            e.Property(u => u.Designation).HasMaxLength(80);
            e.Property(u => u.CompanyName).HasMaxLength(150).IsRequired();
            e.Property(u => u.CompanyAddress).HasMaxLength(200);
            e.Property(u => u.TaxRegistrationNumber).HasMaxLength(60);
            e.Property(u => u.City).HasMaxLength(80).IsRequired();
            e.Property(u => u.Province).HasMaxLength(80).IsRequired();
            e.Property(u => u.PostalCode).HasMaxLength(20).IsRequired();
            e.Property(u => u.Country).HasMaxLength(80).IsRequired();
            e.Property(u => u.TimeZone).HasMaxLength(120);
            e.Property(u => u.Phone).HasMaxLength(40).IsRequired();
            e.Property(u => u.BusinessFax).HasMaxLength(40);
            e.Property(u => u.CellPhone).HasMaxLength(40);
            e.Property(u => u.BusinessType).HasMaxLength(80);
            e.Property(u => u.Profession).HasMaxLength(Professions.MaxLength);   // 730
            e.Property(u => u.DomainName).HasMaxLength(255);
            e.Property(u => u.PromotionCode).HasMaxLength(80);
            e.Property(u => u.RegistrationIpAddress).HasMaxLength(64);
            e.HasIndex(u => u.PasswordResetToken);
            e.Property(u => u.PasswordResetToken).HasMaxLength(80);
        });

        // AgentWebsite → AgentUser
        modelBuilder.Entity<AgentWebsite>(e =>
        {
            e.HasOne(w => w.AgentUser)
             .WithMany(u => u.Websites)
             .HasForeignKey(w => w.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(w => w.Template)
             .WithMany(t => t.Websites)
             .HasForeignKey(w => w.TemplateId)
             .OnDelete(DeleteBehavior.Restrict);

            // 552: the domain as the adviser writes it in their emails.
            e.Property(w => w.CustomDomainDisplay).HasMaxLength(255);
            // 578: "en" or "fr".
            e.Property(w => w.SiteLanguage).HasMaxLength(5);
        });

        modelBuilder.Entity<AgentDomain>(e =>
        {
            e.HasIndex(d => d.DomainName).IsUnique();
            e.HasIndex(d => new { d.AgentUserId, d.IsPrimary });
            // 683 (audit 2026-11-26, W07-09): every public request finds its website by host in these two columns too.
            e.HasIndex(d => d.RootDomain);
            e.HasIndex(d => d.WwwDomain);
            e.Property(d => d.DomainName).HasMaxLength(255).IsRequired();
            e.Property(d => d.RootDomain).HasMaxLength(255);
            e.Property(d => d.WwwDomain).HasMaxLength(255);
            e.Property(d => d.DnsTarget).HasMaxLength(255);
            e.Property(d => d.DnsStatus).HasMaxLength(40).IsRequired();
            e.Property(d => d.AzureBindingStatus).HasMaxLength(40).IsRequired();
            e.Property(d => d.SslStatus).HasMaxLength(40).IsRequired();
            e.Property(d => d.LastError).HasMaxLength(1000);
            e.Property(d => d.RootAzureBindingStatus).HasMaxLength(40).IsRequired();
            e.Property(d => d.RootSslStatus).HasMaxLength(40).IsRequired();
            e.Property(d => d.CaaBlockingName).HasMaxLength(255).IsRequired();
            e.Property(d => d.VerificationToken).HasMaxLength(64).IsRequired();   // 592

            e.HasOne(d => d.AgentUser)
             .WithMany()
             .HasForeignKey(d => d.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(d => d.AgentWebsite)
             .WithMany(w => w.Domains)
             .HasForeignKey(d => d.AgentWebsiteId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // 592: addresses waiting to be removed from Azure. No foreign key on purpose: the adviser may be erased,
        // and the record must outlive them until Azure confirms.
        modelBuilder.Entity<DomainCleanup>(e =>
        {
            e.Property(c => c.HostName).HasMaxLength(255).IsRequired();
            e.Property(c => c.Reason).HasMaxLength(40).IsRequired();
            e.Property(c => c.LastError).HasMaxLength(1000).IsRequired();
            e.Property(c => c.Outcome).HasMaxLength(40).IsRequired();
            e.HasIndex(c => new { c.DoneAt, c.NextAttemptAt });
            e.HasIndex(c => c.FormerAgentUserId);
        });

        // 592: one proof value per adviser and domain name.
        modelBuilder.Entity<DomainClaimToken>(e =>
        {
            e.Property(t => t.ProvenName).HasMaxLength(255).IsRequired();
            e.Property(t => t.Token).HasMaxLength(64).IsRequired();
            e.HasIndex(t => new { t.AgentUserId, t.ProvenName }).IsUnique();
        });

        // Client → AgentUser
        modelBuilder.Entity<WebsitePage>(e =>
        {
            e.HasIndex(p => new { p.AgentWebsiteId, p.Slug }).IsUnique();
            e.Property(p => p.Title).HasMaxLength(160).IsRequired();
            e.Property(p => p.Slug).HasMaxLength(120).IsRequired();
            e.Property(p => p.NavigationLabel).HasMaxLength(100).IsRequired();
            e.Property(p => p.MetaTitle).HasMaxLength(180);
            e.Property(p => p.MetaDescription).HasMaxLength(320);
            e.Property(p => p.OldAddresses).HasMaxLength(2000);
            e.Property(p => p.Language).HasMaxLength(5);
            e.HasOne(p => p.AgentWebsite)
             .WithMany(w => w.Pages)
             .HasForeignKey(p => p.AgentWebsiteId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(p => p.ParentPage)
             .WithMany(p => p.ChildPages)
             .HasForeignKey(p => p.ParentPageId)
             .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WebsiteContentBlock>(e =>
        {
            e.Property(b => b.BlockType).HasMaxLength(40).IsRequired();
            e.Property(b => b.Heading).HasMaxLength(220);
            e.Property(b => b.Subheading).HasMaxLength(500);
            e.Property(b => b.ImageUrl).HasMaxLength(1000);
            e.Property(b => b.ButtonText).HasMaxLength(100);
            e.Property(b => b.ButtonUrl).HasMaxLength(1000);
            e.HasOne(b => b.WebsitePage)
             .WithMany(p => p.Blocks)
             .HasForeignKey(b => b.WebsitePageId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // 578: what an article's picture shows.
        modelBuilder.Entity<Article>(e => e.Property(a => a.ImageDescription).HasMaxLength(300));

        modelBuilder.Entity<WebsiteMediaAsset>(e =>
        {
            e.Property(a => a.OriginalFileName).HasMaxLength(255).IsRequired();
            e.Property(a => a.BlobUrl).HasMaxLength(1000).IsRequired();
            e.Property(a => a.ContentType).HasMaxLength(100).IsRequired();
            e.Property(a => a.ContentSha256).HasMaxLength(64);
            e.Property(a => a.Description).HasMaxLength(300);
            e.HasOne(a => a.AgentWebsite)
             .WithMany(w => w.MediaAssets)
             .HasForeignKey(a => a.AgentWebsiteId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WebsiteLead>(e =>
        {
            e.HasIndex(l => new { l.AgentUserId, l.IsRead, l.Status });
            // 683 (audit 2026-11-26, L01-23): the hourly lead-notification counts (StartupSchemaRepair.WebsiteLeadNotificationIndex).
            e.HasIndex(l => new { l.NotificationSent, l.NotificationSentAt, l.CreatedAt });
            e.Property(l => l.SubmissionType).HasMaxLength(30).IsRequired();
            e.Property(l => l.FirstName).HasMaxLength(80).IsRequired();
            e.Property(l => l.LastName).HasMaxLength(80);
            e.Property(l => l.Email).HasMaxLength(200).IsRequired();
            e.Property(l => l.Phone).HasMaxLength(40);
            e.Property(l => l.SourceDomain).HasMaxLength(255);
            e.Property(l => l.SourcePage).HasMaxLength(500);
            e.Property(l => l.Referrer).HasMaxLength(1000);
            e.Property(l => l.IpAddress).HasMaxLength(64);
            e.Property(l => l.Status).HasMaxLength(30).IsRequired();
            e.Property(l => l.ProcessingNote).HasMaxLength(500);
            e.HasOne(l => l.AgentUser).WithMany().HasForeignKey(l => l.AgentUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(l => l.AgentWebsite).WithMany().HasForeignKey(l => l.AgentWebsiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(l => l.WebsitePage).WithMany().HasForeignKey(l => l.WebsitePageId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(l => l.Client).WithMany().HasForeignKey(l => l.ClientId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WebsitePageView>(e =>
        {
            e.HasIndex(v => new { v.AgentWebsiteId, v.CreatedAt });
            e.HasIndex(v => new { v.AgentWebsiteId, v.VisitorHash, v.CreatedAt });
            e.Property(v => v.SourceDomain).HasMaxLength(255).IsRequired();
            e.Property(v => v.Path).HasMaxLength(500).IsRequired();
            e.Property(v => v.ReferrerHost).HasMaxLength(255);
            e.Property(v => v.VisitorHash).HasMaxLength(64).IsRequired();
            e.HasOne(v => v.AgentWebsite).WithMany().HasForeignKey(v => v.AgentWebsiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(v => v.WebsitePage).WithMany().HasForeignKey(v => v.WebsitePageId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WebsiteStarterPage>(e =>
        {
            e.HasIndex(p => new { p.BusinessType, p.BillingRuleId, p.Slug }).IsUnique();
            e.Property(p => p.BusinessType).HasMaxLength(80).IsRequired();
            e.Property(p => p.Title).HasMaxLength(160).IsRequired();
            e.Property(p => p.Slug).HasMaxLength(120).IsRequired();
            e.Property(p => p.NavigationLabel).HasMaxLength(100).IsRequired();
            e.Property(p => p.MetaTitle).HasMaxLength(180);
            e.Property(p => p.MetaDescription).HasMaxLength(320);
            e.HasOne(p => p.BillingRule)
             .WithMany()
             .HasForeignKey(p => p.BillingRuleId)
             .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WebsiteStarterBlock>(e =>
        {
            e.Property(b => b.BlockType).HasMaxLength(40).IsRequired();
            e.Property(b => b.Heading).HasMaxLength(220);
            e.Property(b => b.Subheading).HasMaxLength(500);
            e.Property(b => b.ImageUrl).HasMaxLength(1000);
            e.Property(b => b.ButtonText).HasMaxLength(100);
            e.Property(b => b.ButtonUrl).HasMaxLength(1000);
            e.HasOne(b => b.WebsiteStarterPage)
             .WithMany(p => p.Blocks)
             .HasForeignKey(b => b.WebsiteStarterPageId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WebsiteStarterArticle>(e =>
        {
            e.Property(a => a.BusinessType).HasMaxLength(80).IsRequired();
            e.Property(a => a.Title).HasMaxLength(200).IsRequired();
            e.Property(a => a.Summary).HasMaxLength(500);
            e.Property(a => a.ImageUrl).HasMaxLength(1000);
        });

        modelBuilder.Entity<Client>(e =>
        {
            // 683 (D03-05): the invitation token has the length its column has, and the index the activation page
            // finds it by (StartupSchemaRepair adds both to a database that is already there).
            e.Property(c => c.PortalInviteToken).HasMaxLength(80);
            e.HasIndex(c => c.PortalInviteToken);
            e.Property(c => c.FirstName).HasMaxLength(80).IsRequired();
            e.Property(c => c.LastName).HasMaxLength(80).IsRequired();
            e.Property(c => c.CompanyName).HasMaxLength(150);
            e.Property(c => c.Email).HasMaxLength(200).IsRequired();
            e.Property(c => c.Email2).HasMaxLength(200);
            e.Property(c => c.Phone).HasMaxLength(40);
            e.Property(c => c.HomePhone2).HasMaxLength(40);
            e.Property(c => c.BusinessPhone).HasMaxLength(40);
            e.Property(c => c.BusinessPhone2).HasMaxLength(40);
            e.Property(c => c.CellPhone).HasMaxLength(40);
            e.Property(c => c.CellPhone2).HasMaxLength(40);
            e.Property(c => c.Fax).HasMaxLength(40);
            e.Property(c => c.Fax2).HasMaxLength(40);
            e.Property(c => c.Address).HasMaxLength(200);
            e.Property(c => c.UnitNumber).HasMaxLength(40);
            e.Property(c => c.City).HasMaxLength(80);
            e.Property(c => c.Province).HasMaxLength(80);
            e.Property(c => c.PostalCode).HasMaxLength(20);
            e.Property(c => c.Country).HasMaxLength(80);

            e.HasOne(c => c.AgentUser)
             .WithMany(u => u.Clients)
             .HasForeignKey(c => c.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasMany(c => c.Categories)
             .WithMany(cat => cat.Clients);
        });

        // ClientComment → Client
        modelBuilder.Entity<ClientComment>(e =>
        {
            e.HasOne(cc => cc.Client)
             .WithMany(c => c.Comments)
             .HasForeignKey(cc => cc.ClientId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ClientFollowUp>(e =>
        {
            e.Property(f => f.Title).HasMaxLength(160).IsRequired();
            e.Property(f => f.Notes).HasMaxLength(1000);

            e.HasOne(f => f.Client)
             .WithMany(c => c.FollowUps)
             .HasForeignKey(f => f.ClientId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // Billing → AgentUser, BillingRule
        // Wave-2 D: the cancellation-outcome fence. BillingId is the PK, so the second door's
        // INSERT collides and its whole mint rolls back with it. See BillingCancellationClaim.
        modelBuilder.Entity<BillingCancellationClaim>(e =>
        {
            e.HasKey(x => x.BillingId);
            e.Property(x => x.BillingId).ValueGeneratedNever();
            e.Property(x => x.Trigger).HasMaxLength(64);
        });

        modelBuilder.Entity<Billing>(e =>
        {
            e.HasOne(b => b.AgentUser)
             .WithMany(u => u.Billings)
             .HasForeignKey(b => b.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(b => b.BillingRule)
             .WithMany()
             .HasForeignKey(b => b.BillingRuleId)
             .OnDelete(DeleteBehavior.Restrict);

            e.Property(b => b.Amount).HasPrecision(10, 2);
        });

        // Invoice → Billing
        modelBuilder.Entity<Invoice>(e =>
        {
            e.HasOne(i => i.Billing)
             .WithMany(b => b.Invoices)
             .HasForeignKey(i => i.BillingId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(i => i.InvoiceNumber).IsUnique();
            e.Property(i => i.SubTotal).HasPrecision(10, 2);
            e.Property(i => i.TaxAmount).HasPrecision(10, 2);
            // (7,5), not (7,4): Quebec's combined GST+QST is 14.975% and a 4-decimal column rounds
            // 0.14975 to 0.1498, which is how invoices came to display "14.980 %" (2026-08-10).
            e.Property(i => i.TaxRate).HasPrecision(7, 5);
        });

        // The tail of the ORIGINAL Invoice configuration (the splice above closed its block).
        modelBuilder.Entity<Invoice>(e =>
        {
            e.Property(i => i.TaxRegion).HasMaxLength(80);
            e.Property(i => i.Total).HasPrecision(10, 2);
            e.Property(i => i.BillToName).HasMaxLength(200);
            e.Property(i => i.BillToCompany).HasMaxLength(200);
            e.Property(i => i.BillToEmail).HasMaxLength(255);
            e.Property(i => i.BillToAddress).HasMaxLength(500);
        });

        // LOW-3 (wave 5): the client-invoice sibling gets the same precision as the platform
        // invoice -- 0.14975 must survive both tables.
        modelBuilder.Entity<ClientInvoice>(e =>
        {
            e.Property(i => i.TaxRate).HasPrecision(7, 5);
            // Model/DDL alignment: the raw table types these varchar(40)/varchar(80) and indexes
            // them (UX_ClientInvoices_Agent_DocumentNumber, IX_ClientInvoices_ViewToken); an
            // unbounded model column becomes longtext on a model-built database and MySQL
            // refuses to index it (error 1170).
            e.Property(i => i.DocumentNumber).HasMaxLength(40);
            e.Property(i => i.ViewToken).HasMaxLength(80);
        });

        // 571: sites brought in from the Template Builder; listed per site. No foreign keys: the row
        // is a record of an operation and goes with the adviser (AgentDataEraser).
        modelBuilder.Entity<WebsiteBuilderImport>(e =>
        {
            e.Property(i => i.Status).HasMaxLength(20);
            e.Property(i => i.FileName).HasMaxLength(200);
            e.Property(i => i.PackageSha256).HasMaxLength(64);
            e.Property(i => i.TemplateName).HasMaxLength(60);
            e.Property(i => i.Theme).HasMaxLength(20);
            e.Property(i => i.HandoverId).HasMaxLength(20);
            e.Property(i => i.UploadedBy).HasMaxLength(100);
            e.Property(i => i.AppliedBy).HasMaxLength(100);
            e.Property(i => i.PreviewKey).HasMaxLength(64);
            e.Property(i => i.Source).HasMaxLength(20).HasDefaultValue(WebsiteBuilderImportSources.Staff);
            e.HasIndex(i => i.AgentUserId);
            e.HasIndex(i => i.AgentWebsiteId);
        });

        // 585: the builder for customers (Beta). The switch, one row per adviser keyed by the adviser
        // (no navigation, no foreign key: it goes with the account through AgentDataEraser); the passes
        // and sessions iPro gave the builder, found by their token's hash; and the erasures still owed.
        modelBuilder.Entity<AgentBuilderBeta>(e =>
        {
            e.ToTable("AgentBuilderBeta");
            e.HasKey(b => b.AgentUserId);
            e.Property(b => b.AgentUserId).ValueGeneratedNever();
            e.Property(b => b.Tenant).HasMaxLength(40);
            e.Property(b => b.ChangedBy).HasMaxLength(100);
            e.HasIndex(b => b.Tenant).IsUnique();
        });
        modelBuilder.Entity<WebsiteBuilderSession>(e =>
        {
            e.Property(s => s.Kind).HasMaxLength(10);
            e.Property(s => s.TokenSha256).HasMaxLength(64);
            e.Property(s => s.HandoverId).HasMaxLength(20);
            e.Property(s => s.PasswordStamp).HasMaxLength(64);
            e.Property(s => s.TwoStepStamp).HasMaxLength(64);
            e.Property(s => s.PortalOrigin).HasMaxLength(BuilderPortalOrigin.MaxLength);
            e.HasIndex(s => s.TokenSha256).IsUnique();
            e.HasIndex(s => s.AgentUserId);
            e.HasIndex(s => s.ExpiresAt);
        });
        modelBuilder.Entity<BuilderTenantErasure>(e =>
        {
            e.Property(x => x.Tenant).HasMaxLength(40);
            e.Property(x => x.LastError).HasMaxLength(300);
            e.HasIndex(x => x.Tenant);
        });

        // 624: one row per adviser and address; goes with the adviser (AgentDataEraser), no foreign key.
        modelBuilder.Entity<ContactEmailSuppression>(e =>
        {
            e.Property(s => s.EmailHash).HasMaxLength(64);
            e.Property(s => s.Source).HasMaxLength(EmailOptOut.SourceMaxLength);
            e.HasIndex(s => new { s.AgentUserId, s.EmailHash }).IsUnique();
        });

        // 572: sites handed to the Template Builder; found by the hand-over's id when a package comes
        // back, listed per site. No foreign keys, like the imports above.
        modelBuilder.Entity<WebsiteBuilderHandover>(e =>
        {
            e.Property(h => h.HandoverId).HasMaxLength(20);
            e.Property(h => h.SessionTokenSha256).HasMaxLength(64);
            e.Property(h => h.IssuedBy).HasMaxLength(100);
            e.Property(h => h.TemplateName).HasMaxLength(60);
            e.Property(h => h.PackageSha256).HasMaxLength(64);
            e.Property(h => h.LogoUrl).HasMaxLength(500);
            e.HasIndex(h => h.HandoverId).IsUnique();
            e.HasIndex(h => h.AgentUserId);
            e.HasIndex(h => h.AgentWebsiteId);
        });

        // 472: the client recycle bin; listed per agent, purged by PurgeAfter.
        modelBuilder.Entity<ClientRecycleBinItem>(e =>
        {
            e.Property(i => i.DisplayName).HasMaxLength(200);
            e.Property(i => i.Email).HasMaxLength(320);
            e.HasIndex(i => i.AgentUserId);
            e.HasIndex(i => i.PurgeAfter);
        });

        // 498: one row per adviser, keyed by the adviser; goes with the account. No navigation on
        // AgentUser on purpose -- nothing that loads an adviser should ever touch this table.
        modelBuilder.Entity<AgentFollowUpReminder>(e =>
        {
            e.HasKey(r => r.AgentUserId);
            e.Property(r => r.AgentUserId).ValueGeneratedNever();
            e.Property(r => r.IsEnabled).HasDefaultValue(true);
            e.HasOne(r => r.AgentUser).WithOne().HasForeignKey<AgentFollowUpReminder>(r => r.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });

        // 632 (2026-11-24): the Google account the follow-ups were written to, for AgentFollowUpReminder's reason above.
        modelBuilder.Entity<AgentGoogleCalendarAccount>(e =>
        {
            e.HasKey(r => r.AgentUserId);
            e.Property(r => r.AgentUserId).ValueGeneratedNever();
            e.Property(r => r.AccountHash).HasMaxLength(64);
            e.HasOne(r => r.AgentUser).WithOne().HasForeignKey<AgentGoogleCalendarAccount>(r => r.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });
        // 632: the copies of an adviser's Google events are found by adviser and event, and Disconnect deletes them by
        // adviser inside a transaction: without this index that DELETE read, and held, every adviser's rows.
        // varchar(255), as StartupSchemaRepair has always made it (a text column cannot be indexed).
        modelBuilder.Entity<ExternalCalendarEvent>(e =>
        {
            e.Property(x => x.GoogleEventId).HasMaxLength(255);
            e.Property(x => x.Title).HasMaxLength(500);   // as StartupSchemaRepair makes it; the sync cuts to it (S01-06)
            e.HasIndex(x => new { x.AgentUserId, x.GoogleEventId });
        });
        // TODO 748 (X05-06): events iPro still owes Google a delete for. Found by adviser (the sync job, and the
        // eraser when an adviser is deleted), so indexed by adviser. No relationship, like ExternalCalendarEvents:
        // AgentDataEraser removes the rows. Lengths as StartupSchemaRepair.EnsureClientPortalSchemaAsync makes them.
        modelBuilder.Entity<GoogleCalendarPendingDelete>(e =>
        {
            e.Property(x => x.GoogleCalendarId).HasMaxLength(GoogleCalendarPendingDelete.GoogleCalendarIdLength);
            e.Property(x => x.GoogleEventId).HasMaxLength(GoogleCalendarPendingDelete.GoogleEventIdLength);
            e.Property(x => x.AccountHash).HasMaxLength(GoogleCalendarPendingDelete.AccountHashLength);
            e.Property(x => x.LastError).HasMaxLength(GoogleCalendarPendingDelete.LastErrorLength);
            e.HasIndex(x => x.AgentUserId);
        });

        // 661: Google review requests; both their own tables, for AgentFollowUpReminder's reason above.
        modelBuilder.Entity<AgentGoogleReviewSettings>(e =>
        {
            e.HasKey(r => r.AgentUserId);
            e.Property(r => r.AgentUserId).ValueGeneratedNever();
            e.Property(r => r.ReviewUrl).HasMaxLength(GoogleReviews.MaxUrlLength);
            e.HasOne(r => r.AgentUser).WithOne().HasForeignKey<AgentGoogleReviewSettings>(r => r.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ClientGoogleReviewRequest>(e =>
        {
            e.HasIndex(r => new { r.ClientId, r.SentAt });
            e.HasIndex(r => r.AgentUserId);
        });

        // 678 (audit F-4): AI drafting per adviser and day.
        modelBuilder.Entity<AiAdviserDailyUsage>(e =>
        {
            e.HasKey(u => new { u.AgentUserId, u.Date });
        });

        // 683 (audit 2026-11-26, W01-02 and W03-01): an allowance of emails per adviser and purpose. No
        // relationship, like the row above: the rows go with the account through AgentDataEraser's map.
        modelBuilder.Entity<AdviserSendAllowance>(e =>
        {
            e.HasKey(a => new { a.AgentUserId, a.Purpose });
            e.Property(a => a.Purpose).HasMaxLength(40);
        });

        // 683 (audit 2026-11-26, W01-03): the welcome email a sign-up is owed until its subscription starts. No
        // relationship: the row goes with the account through AgentDataEraser's map.
        modelBuilder.Entity<PendingSignupWelcome>(e =>
        {
            e.HasKey(w => w.AgentUserId);
            e.Property(w => w.AgentUserId).ValueGeneratedNever();
        });

        // 683 (audit 2026-11-26, W11-03): every delivery, open, bounce or complaint the email provider reports
        // is matched to its row by message id (EmailEventCorrelation), table after table. Only the newsletter
        // and invoice tables had an index on it, so each event for a drip step, card, letter, poll or
        // Did You Know email read up to five whole tables. The column is varchar(200) in the database already
        // (StartupSchemaRepair, EmailDeliverySchema); the length here lets the model carry the index too.
        // The same index is added to an existing database by EmailDeliverySchema.EnsureAsync, under this name.
        modelBuilder.Entity<DripCampaignStepSend>(e => { e.Property(r => r.SendGridMessageId).HasMaxLength(200); e.HasIndex(r => r.SendGridMessageId); });
        modelBuilder.Entity<ECardRecipient>(e => { e.Property(r => r.SendGridMessageId).HasMaxLength(200); e.HasIndex(r => r.SendGridMessageId); });
        modelBuilder.Entity<ELetterRecipient>(e => { e.Property(r => r.SendGridMessageId).HasMaxLength(200); e.HasIndex(r => r.SendGridMessageId); });
        // 683 (W05-10, A03-04, D03-03): both hold a key of up to 80 characters, as StartupSchemaRepair now makes them.
        modelBuilder.Entity<ECard>(e => e.Property(c => c.Occasion).HasMaxLength(StartupSchemaRepair.KeyLength));
        modelBuilder.Entity<ELetter>(e => e.Property(l => l.TemplateKey).HasMaxLength(StartupSchemaRepair.KeyLength));
        modelBuilder.Entity<PollRecipient>(e => { e.Property(r => r.SendGridMessageId).HasMaxLength(200); e.HasIndex(r => r.SendGridMessageId); });
        // 683 (D03-07): the adviser index on the tables whose entity has no adviser navigation (EF adds one by itself
        // where it has). StartupSchemaRepair.EnsureAdviserIndexesAsync adds them to a database that is already there.
        modelBuilder.Entity<Article>().HasIndex(x => x.AgentUserId);
        modelBuilder.Entity<ClientCategory>().HasIndex(x => x.AgentUserId);
        modelBuilder.Entity<OperateLog>().HasIndex(x => x.AgentUserId);
        modelBuilder.Entity<AgentDocument>().HasIndex(x => x.AgentUserId);
        modelBuilder.Entity<SocialPostDraft>().HasIndex(x => x.AgentUserId);
        modelBuilder.Entity<TestimonialSubmission>().HasIndex(x => x.AgentUserId);
        // 683 (audit 2026-11-26, W03-29): the token the public testimonial page looks up, under the name
        // StartupSchemaRepair.EnsureTestimonialSubmissionSchemaAsync gives it; 80 is the column's size there (an index
        // cannot be made on the longtext an unsized string would be).
        modelBuilder.Entity<TestimonialSubmission>(e => { e.Property(x => x.RequestToken).HasMaxLength(80); e.HasIndex(x => x.RequestToken); });
        modelBuilder.Entity<ClientInvoiceEmail>().HasIndex(x => x.AgentUserId);
        modelBuilder.Entity<Invoice>().HasIndex(x => x.AgentUserId);
        modelBuilder.Entity<GoogleCalendarConnection>().HasIndex(x => x.AgentUserId);
        // TODO 698: deleting a client deletes these rows by client (ClientDataEraser); neither entity has a client
        // navigation, so EF added no index. StartupSchemaRepair.EnsureClientIndexesAsync adds them to a database
        // that is already there, under these names.
        modelBuilder.Entity<PollRecipient>().HasIndex(x => x.ClientId);
        modelBuilder.Entity<ClientInvoiceEmail>().HasIndex(x => x.ClientId);

        modelBuilder.Entity<DidYouKnowEmailQueueItem>(e =>
        {
            e.Property(r => r.SendGridMessageId).HasMaxLength(200); e.HasIndex(r => r.SendGridMessageId);
            // 683 (W06-08): the two columns Email Activity reads this queue by.
            e.HasIndex(r => r.ClientId);
            e.HasIndex(r => r.ArticleId);
        });

        // 683 (audit 2026-11-26, A03-02, D02-03, A03-06): what iPro ships and has already put into the library
        // (SeedLedger). One row per kind and key.
        modelBuilder.Entity<SeededItem>(e =>
        {
            e.Property(s => s.Kind).HasMaxLength(40).IsRequired();
            e.Property(s => s.SeedKey).HasMaxLength(SeedLedger.KeyMaxLength).IsRequired();
            e.HasIndex(s => new { s.Kind, s.SeedKey }).IsUnique();
        });

        // 683 (A03-06): the key of the form a new site's Request Meeting page gets.
        modelBuilder.Entity<WebsiteStarterForm>(e => e.Property(f => f.SystemKey).HasMaxLength(40));

        // 678 (audit D-4): a website sign-up waits for the person's own click (double opt-in).
        modelBuilder.Entity<EmailSignupConfirmation>(e =>
        {
            e.Property(r => r.Kind).HasMaxLength(20).IsRequired();
            e.Property(r => r.TokenHash).HasMaxLength(EmailSignupConfirmation.TokenHashLength).IsRequired();
            e.Property(r => r.SentToHash).HasMaxLength(EmailSignupConfirmation.TokenHashLength);   // 683 (EML-3)
            e.Property(r => r.SourceDomain).HasMaxLength(255).IsRequired();
            e.HasIndex(r => r.TokenHash).IsUnique();
            e.HasIndex(r => new { r.ClientId, r.Kind, r.CreatedAt });
            e.HasIndex(r => r.AgentUserId);
            e.HasIndex(r => new { r.AgentUserId, r.CreatedAt });   // 683 (EML-8): the hourly count per adviser
        });

        // 646: keep my own website; its own table, for AgentFollowUpReminder's reason above.
        modelBuilder.Entity<AgentOwnWebsite>(e =>
        {
            e.HasKey(r => r.AgentUserId);
            e.Property(r => r.AgentUserId).ValueGeneratedNever();
            e.Property(r => r.WebsiteUrl).HasMaxLength(AgentOwnWebsite.MaxUrlLength);
            e.Property(r => r.FormKey).HasMaxLength(32).IsRequired();
            e.HasIndex(r => r.FormKey).IsUnique();
            e.Property(r => r.SetupFeeWaived).HasPrecision(10, 2);
            e.Property(r => r.SetupFeeOrderId).HasMaxLength(80);
            e.Property(r => r.SetupFeeOrderTotal).HasPrecision(10, 2);
            e.HasOne(r => r.AgentUser).WithOne().HasForeignKey<AgentOwnWebsite>(r => r.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });

        // 523 (slice 3): the adviser's invoice-reminder schedule (one row per adviser) and the stages
        // sent per invoice; both their own tables, for AgentFollowUpReminder's reason above.
        modelBuilder.Entity<ClientInvoiceReminderSettings>(e =>
        {
            e.HasKey(r => r.AgentUserId);
            e.Property(r => r.AgentUserId).ValueGeneratedNever();
            e.Property(r => r.BeforeDueMessage).HasMaxLength(1000);
            e.Property(r => r.OnDueMessage).HasMaxLength(1000);
            e.Property(r => r.OverdueMessage).HasMaxLength(1000);
            e.HasOne(r => r.AgentUser).WithOne().HasForeignKey<ClientInvoiceReminderSettings>(r => r.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });
        // 660: what an adviser asks a client for, and the adviser's saved lists.
        modelBuilder.Entity<ClientDocumentRequest>(e =>
        {
            e.Property(r => r.Title).HasMaxLength(ClientDocumentRequest.MaxTitle);
            e.Property(r => r.Note).HasMaxLength(ClientDocumentRequest.MaxNote);
            e.Property(r => r.EmailError).HasMaxLength(500);
            e.Property(r => r.DueDate).HasColumnType("date");
            e.HasIndex(r => r.ClientId);
            e.HasOne(r => r.Client).WithMany().HasForeignKey(r => r.ClientId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ClientDocumentRequestItem>(e =>
        {
            e.Property(i => i.Name).HasMaxLength(ClientDocumentRequestItem.MaxName);
            e.Property(i => i.AskedAgainReason).HasMaxLength(ClientDocumentRequestItem.MaxReason);
            e.Property(i => i.ClientNote).HasMaxLength(ClientDocumentRequestItem.MaxReason);
            e.HasIndex(i => i.ClientDocumentRequestId);
            e.HasOne(i => i.ClientDocumentRequest).WithMany(r => r.Items).HasForeignKey(i => i.ClientDocumentRequestId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<DocumentRequestTemplate>(e =>
        {
            e.Property(t => t.Name).HasMaxLength(DocumentRequestTemplate.MaxName);
            e.HasIndex(t => t.AgentUserId);
        });
        // 658: online self-booking. No foreign key to the client: a visitor's held booking has none yet, and the erasers
        // remove a client's bookings by name.
        modelBuilder.Entity<BookingSettings>(e =>
        {
            e.HasKey(s => s.AgentUserId);
            e.Property(s => s.AgentUserId).ValueGeneratedNever();
            e.Property(s => s.PublicKey).HasMaxLength(40);
            e.Property(s => s.WeeklyHours).HasMaxLength(1000);
            e.HasIndex(s => s.PublicKey).IsUnique();
            e.HasOne<AgentUser>().WithOne().HasForeignKey<BookingSettings>(s => s.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<StockPicture>(e =>   // 780: one library for every adviser, so no adviser's number on it
        {
            e.Property(p => p.Url).HasMaxLength(StockPicture.UrlMax);
            e.Property(p => p.BannerUrl).HasMaxLength(StockPicture.UrlMax);
            e.Property(p => p.Name).HasMaxLength(StockPicture.NameMax);
            e.Property(p => p.Category).HasMaxLength(StockPicture.CategoryMax);
            e.Property(p => p.Source).HasMaxLength(StockPicture.SourceMax);
            e.Property(p => p.AddedBy).HasMaxLength(100);
            e.HasIndex(p => p.Url).IsUnique();
        });
        modelBuilder.Entity<FirstPagesDraft>(e =>   // 730: one an account
        {
            e.Property(d => d.Status).HasMaxLength(FirstPagesStatus.MaxLength);
            e.Property(d => d.AnswersJson).HasColumnType("longtext");
            e.Property(d => d.ProposalJson).HasColumnType("longtext");
            e.HasIndex(d => d.AgentUserId).IsUnique();
        });
        modelBuilder.Entity<CalendarLink>(e =>   // 774
        {
            e.HasKey(l => l.AgentUserId);
            e.Property(l => l.AgentUserId).ValueGeneratedNever();
            e.Property(l => l.LinkKey).HasMaxLength(40);
            e.HasIndex(l => l.LinkKey).IsUnique();
            e.HasOne<AgentUser>().WithOne().HasForeignKey<CalendarLink>(l => l.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<MeetingType>(e =>
        {
            e.Property(t => t.Name).HasMaxLength(MeetingType.MaxName);
            e.Property(t => t.Place).HasMaxLength(MeetingType.MaxPlace);
            e.HasIndex(t => t.AgentUserId);
        });
        modelBuilder.Entity<Booking>(e =>
        {
            e.Property(b => b.LinkKey).HasMaxLength(40);
            e.HasIndex(b => b.LinkKey);
            e.Property(b => b.MeetingName).HasMaxLength(MeetingType.MaxName);
            e.Property(b => b.Place).HasMaxLength(MeetingType.MaxPlace);
            e.Property(b => b.FirstName).HasMaxLength(80);
            e.Property(b => b.LastName).HasMaxLength(80);
            e.Property(b => b.Email).HasMaxLength(200);
            e.Property(b => b.Phone).HasMaxLength(40);
            e.Property(b => b.Note).HasMaxLength(Booking.MaxNote);
            e.Ignore(b => b.EndsAt);
            e.HasIndex(b => new { b.AgentUserId, b.StartsAt });
            e.HasIndex(b => b.ClientId);
            e.HasIndex(b => b.ClientFollowUpId);
        });
        modelBuilder.Entity<ClientInvoiceReminderSend>(e =>
        {
            e.Property(r => r.Stage).HasMaxLength(20);
            e.HasIndex(r => new { r.ClientInvoiceId, r.Stage }).IsUnique();
            e.HasOne(r => r.ClientInvoice).WithMany().HasForeignKey(r => r.ClientInvoiceId).OnDelete(DeleteBehavior.Cascade);
        });

        // 527: the adviser's payment processors (one row per adviser and provider) and the payments
        // they report (one row per processor event, the replay guard); own tables, 498's reason.
        modelBuilder.Entity<AgentPaymentConnection>(e =>
        {
            e.Property(c => c.Provider).HasMaxLength(20);
            e.Property(c => c.ExternalAccountId).HasMaxLength(100);
            e.Property(c => c.DisplayName).HasMaxLength(200);
            e.Property(c => c.EncryptedTokens).HasMaxLength(4000);
            e.HasIndex(c => new { c.AgentUserId, c.Provider }).IsUnique();
            e.HasOne(c => c.AgentUser).WithMany().HasForeignKey(c => c.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });
        // 683 (audit 2026-11-26, D01-02): a Stripe account iPro is owed a disconnect from, after its adviser was
        // deleted. No relationship and no AgentUserId: it outlives the account it came from (like GoogleRevocation).
        modelBuilder.Entity<StripeDeauthorization>(e =>
        {
            e.Property(d => d.ExternalAccountId).HasMaxLength(StripeDeauthorization.ExternalAccountIdLength);
        });
        // 527 (2026-09-28): the adviser's payment methods by link or code -- one row per adviser and method.
        modelBuilder.Entity<AgentPaymentMethod>(e =>
        {
            e.Property(m => m.Method).HasMaxLength(20);
            e.Property(m => m.Value).HasMaxLength(500);
            e.Property(m => m.Note).HasMaxLength(200);
            e.HasIndex(m => new { m.AgentUserId, m.Method }).IsUnique();
            e.HasOne(m => m.AgentUser).WithMany().HasForeignKey(m => m.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<ClientInvoicePayment>(e =>
        {
            e.Property(p => p.Provider).HasMaxLength(20);
            e.Property(p => p.ProviderEventId).HasMaxLength(100);
            e.Property(p => p.ProviderPaymentId).HasMaxLength(100);
            e.Property(p => p.Currency).HasMaxLength(10);
            e.Property(p => p.Amount).HasColumnType("decimal(18,2)");
            e.Property(p => p.Fee).HasColumnType("decimal(18,2)");
            e.HasIndex(p => new { p.Provider, p.ProviderEventId }).IsUnique();
            e.HasIndex(p => p.ClientInvoiceId);
            e.HasOne(p => p.ClientInvoice).WithMany().HasForeignKey(p => p.ClientInvoiceId).OnDelete(DeleteBehavior.Cascade);
        });

        // 512: views of the platform's own public pages, and where a self-registered adviser came from.
        modelBuilder.Entity<PlatformPageView>(e =>
        {
            e.HasIndex(v => v.CreatedAt);
            e.HasIndex(v => new { v.VisitorHash, v.CreatedAt });
            e.Property(v => v.Host).HasMaxLength(255).IsRequired();
            e.Property(v => v.Path).HasMaxLength(200).IsRequired();
            e.Property(v => v.ReferrerHost).HasMaxLength(255);
            e.Property(v => v.Source).HasMaxLength(100);
            e.Property(v => v.Medium).HasMaxLength(100);
            e.Property(v => v.Campaign).HasMaxLength(100);
            e.Property(v => v.VisitorHash).HasMaxLength(64).IsRequired();
        });
        modelBuilder.Entity<PlatformSignupOrigin>(e =>
        {
            e.HasKey(o => o.AgentUserId);
            e.Property(o => o.AgentUserId).ValueGeneratedNever();
            e.HasIndex(o => o.RecordedAt);
            e.Property(o => o.Host).HasMaxLength(255);
            e.Property(o => o.Path).HasMaxLength(200);
            e.Property(o => o.ReferrerHost).HasMaxLength(255);
            e.Property(o => o.Source).HasMaxLength(100);
            e.Property(o => o.Medium).HasMaxLength(100);
            e.Property(o => o.Campaign).HasMaxLength(100);
            e.HasOne(o => o.AgentUser).WithOne().HasForeignKey<PlatformSignupOrigin>(o => o.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });

        // 514: the supplier as it appears on invoices, one row (Id = 1), edited in SuperAdmin.
        modelBuilder.Entity<BillingCompanyProfile>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).ValueGeneratedNever();
            foreach (var name in new[] { nameof(BillingCompanyProfile.Name), nameof(BillingCompanyProfile.AddressLine1), nameof(BillingCompanyProfile.AddressLine2), nameof(BillingCompanyProfile.City), nameof(BillingCompanyProfile.Province), nameof(BillingCompanyProfile.PostalCode), nameof(BillingCompanyProfile.Country), nameof(BillingCompanyProfile.TaxRegistrationNumber), nameof(BillingCompanyProfile.Email), nameof(BillingCompanyProfile.Website) })
                e.Property<string>(name).HasMaxLength(255);
        });

        // 532: Refer a Friend. The ledger (Referral) has no foreign keys on purpose: it is a money record kept with
        // the invoices when either adviser is deleted (AgentDataEraser's FinancialMap), and copies the friend's
        // name so the row stays readable. The code goes with its adviser.
        modelBuilder.Entity<ReferralProgramSettings>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.FriendGiftAmount).HasColumnType("decimal(10,2)");
            e.Property(s => s.ReferrerRewardAmount).HasColumnType("decimal(10,2)");
        });
        modelBuilder.Entity<ReferralCode>(e =>
        {
            e.HasKey(c => c.AgentUserId);
            e.Property(c => c.AgentUserId).ValueGeneratedNever();
            e.Property(c => c.Code).HasMaxLength(20).IsRequired();
            e.HasIndex(c => c.Code).IsUnique();
            e.HasOne(c => c.AgentUser).WithOne().HasForeignKey<ReferralCode>(c => c.AgentUserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<Referral>(e =>
        {
            e.HasIndex(r => r.AgentUserId);
            e.HasIndex(r => r.FriendAgentUserId).IsUnique();
            e.HasIndex(r => r.Stage);
            e.Property(r => r.Code).HasMaxLength(20);
            e.Property(r => r.FriendName).HasMaxLength(200);
            e.Property(r => r.FriendBusiness).HasMaxLength(255);
            e.Property(r => r.FriendEmail).HasMaxLength(255);
            e.Property(r => r.Stage).HasMaxLength(20);
            e.Property(r => r.RewardTaxRegion).HasMaxLength(100);
            e.Property(r => r.RefundPlan).HasMaxLength(500);
            e.Property(r => r.RefundTransactionId).HasMaxLength(200);
            e.Property(r => r.CreditNoteNumber).HasMaxLength(30);
            e.Property(r => r.ClosedReason).HasMaxLength(500);
            e.Property(r => r.VoidedBy).HasMaxLength(100);
            e.Property(r => r.Attention).HasMaxLength(500);
            foreach (var money in new[] { nameof(Referral.GiftAmount), nameof(Referral.RewardAmount), nameof(Referral.GiftSetupDiscount), nameof(Referral.GiftCycle1Discount), nameof(Referral.GiftCycle2Discount), nameof(Referral.RewardNet), nameof(Referral.RewardTax), nameof(Referral.RewardGross) })
                e.Property<decimal>(money).HasColumnType("decimal(10,2)");
            e.Property(r => r.RewardTaxRate).HasColumnType("decimal(9,5)");
        });
        modelBuilder.Entity<ReferralPayPalPlan>(e =>
        {
            e.Property(p => p.PayPalPlanId).HasMaxLength(100);
            e.Property(p => p.Cycle1Price).HasColumnType("decimal(10,2)");
            e.Property(p => p.Cycle2Price).HasColumnType("decimal(10,2)");
            e.Property(p => p.RegularPrice).HasColumnType("decimal(10,2)");
            e.HasIndex(p => new { p.BillingRuleId, p.Period, p.Cycle1Price, p.Cycle2Price, p.RegularPrice }).HasDatabaseName("IX_ReferralPayPalPlans_Shape");
        });

        // 508: the one billing period a promotion code works with; no row = both. Keyed by the code.
        modelBuilder.Entity<PromotionCodePeriodLimit>(e =>
        {
            e.HasKey(l => l.PromotionCodeId);
            e.Property(l => l.PromotionCodeId).ValueGeneratedNever();
            e.HasOne(l => l.PromotionCode).WithOne().HasForeignKey<PromotionCodePeriodLimit>(l => l.PromotionCodeId).OnDelete(DeleteBehavior.Cascade);
        });

        // 418: one counter row per key; the key is the primary key.
        modelBuilder.Entity<NumberSequence>(e =>
        {
            e.HasKey(n => n.Key);
            e.Property(n => n.Key).HasMaxLength(120);
        });

        // 583: the sign-in lock columns belong to SignInLockout's own statements. A save of a row
        // loaded earlier (an adviser's client edit, SuperAdmin's agent Edit, a sign-in's LastLoginAt)
        // writes every column it holds, and would put back a count read before the wrong passwords
        // that came since -- or clear a lock set a moment ago. Ignore = never written by a save.
        modelBuilder.Entity<AgentUser>(e =>
        {
            e.Property(u => u.FailedSignInCount).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            e.Property(u => u.SignInLockedUntil).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            e.Property(u => u.SignInLockNoticeAt).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            // 683 (audit 2026-11-26, L01-06; TODO 702 item 6): SuperAdmin's "AI off" switch is written only by its own
            // statement (AgentsController.SetAiOff). A whole-row save of an adviser loaded before the switch was
            // set would put the old value back and turn AI on again.
            e.Property(u => u.AiDisabled).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            // Decision 36 (2026-12-06): TeamSeats' own statements set and clear it; a whole-row save of an adviser loaded
            // earlier (Profile, SuperAdmin's Edit) must not put an old value back.
            e.Property(u => u.TeamOverLimitSince).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
        });
        modelBuilder.Entity<TeamMember>(e =>
        {
            e.Property(t => t.FailedSignInCount).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            e.Property(t => t.SignInLockedUntil).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            e.Property(t => t.SignInLockNoticeAt).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            e.Property(t => t.SignInLinkHash).HasMaxLength(64);
        });
        // 685 part B: a share link is looked up by its code on every opening of the link.
        modelBuilder.Entity<PollSurvey>(e => e.HasIndex(p => p.ShareCode));
        modelBuilder.Entity<Client>(e =>
        {
            e.Property(c => c.FailedSignInCount).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            e.Property(c => c.SignInLockedUntil).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            e.Property(c => c.SignInLockNoticeAt).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
        });
        modelBuilder.Entity<AdminUser>(e =>
        {
            e.Property(a => a.FailedSignInCount).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            e.Property(a => a.SignInLockedUntil).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
            // 648: raised only by AdminSignIn.EndEverySignInAsync's own statement. A save of a row loaded
            // before "Sign out everywhere" would otherwise put the old number back and let every ended
            // sign-in in again.
            e.Property(a => a.SignInVersion).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Ignore);
        });
        modelBuilder.Entity<SignInNameLock>(e =>
        {
            e.HasKey(n => n.NameKey);
            e.Property(n => n.NameKey).HasMaxLength(80);
            e.HasIndex(n => n.LastFailedAt);
        });

        // 804: no relationship on purpose; a row holds no account, only the hash of a session's random id.
        modelBuilder.Entity<EndedSession>(e =>
        {
            e.HasKey(s => s.SessionKey);
            e.Property(s => s.SessionKey).HasMaxLength(64);
            e.HasIndex(s => s.EndsAt);
        });

        // 593: two-step sign-in. No relationships on purpose: the rows go with the account through
        // AgentDataEraser's map and TwoStepStore.ForgetAsync, as the start-up tables' rows do.
        modelBuilder.Entity<TwoStepSignIn>(e =>
        {
            e.HasIndex(t => new { t.AgentUserId, t.TeamMemberId }).IsUnique();
            e.Property(t => t.Method).HasMaxLength(10);
            e.Property(t => t.ProtectedSecret).HasMaxLength(1000);
            e.Property(t => t.Stamp).HasMaxLength(64);
            e.Property(t => t.EmailCodeHash).HasMaxLength(128);
        });
        modelBuilder.Entity<TwoStepRecoveryCode>(e =>
        {
            e.HasIndex(r => new { r.AgentUserId, r.TeamMemberId });
            e.Property(r => r.CodeHash).HasMaxLength(200);
        });
        modelBuilder.Entity<TwoStepSetupCode>(e =>
        {
            e.HasIndex(c => new { c.AgentUserId, c.TeamMemberId }).IsUnique();
            e.Property(c => c.CodeHash).HasMaxLength(128);
        });
        modelBuilder.Entity<TwoStepRequirement>(e =>
        {
            e.HasKey(r => r.AgentUserId);
            e.Property(r => r.AgentUserId).ValueGeneratedNever();
            e.Property(r => r.RequiredBy).HasMaxLength(200);
        });

        // 452: the invoice's email log. Cascades with the invoice; ProviderMessageId is indexed because
        // every delivery event resolves by it (AzureEmailEventsController.ResolveByMessageIdAsync).
        modelBuilder.Entity<ClientInvoiceEmail>(e =>
        {
            e.HasOne(m => m.ClientInvoice)
             .WithMany(i => i.Emails)
             .HasForeignKey(m => m.ClientInvoiceId)
             .OnDelete(DeleteBehavior.Cascade);
            e.Property(m => m.ToEmail).HasMaxLength(200);
            e.Property(m => m.Subject).HasMaxLength(300);
            e.Property(m => m.ProviderMessageId).HasMaxLength(200);
            e.Property(m => m.LastEvent).HasMaxLength(40);
            e.Property(m => m.FailureReason).HasMaxLength(500);
            e.HasIndex(m => m.ProviderMessageId);
            e.HasIndex(m => m.ClientInvoiceId);
        });

        modelBuilder.Entity<InvoiceLineItem>(e =>
        {
            e.HasOne(i => i.Invoice)
             .WithMany(i => i.LineItems)
             .HasForeignKey(i => i.InvoiceId)
             .OnDelete(DeleteBehavior.Cascade);

            e.Property(i => i.Description).HasMaxLength(200).IsRequired();
            e.Property(i => i.Amount).HasPrecision(10, 2);
        });

        modelBuilder.Entity<SubscriptionChange>(e =>
        {
            e.HasOne(c => c.AgentUser)
             .WithMany()
             .HasForeignKey(c => c.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(c => c.CurrentBillingRule)
             .WithMany()
             .HasForeignKey(c => c.CurrentBillingRuleId)
             .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(c => c.RequestedBillingRule)
             .WithMany()
             .HasForeignKey(c => c.RequestedBillingRuleId)
             .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(c => c.Billing)
             .WithMany()
             .HasForeignKey(c => c.BillingId)
             .OnDelete(DeleteBehavior.SetNull);

            e.Property(c => c.ProratedCredit).HasPrecision(10, 2);
            e.Property(c => c.ProratedCharge).HasPrecision(10, 2);
            e.Property(c => c.AmountDue).HasPrecision(10, 2);
            e.Property(c => c.Currency).HasMaxLength(3).IsRequired();
            // 600: the refund's credit note (StartupSchemaRepair.EnsureRefundCreditNoteSchemaAsync).
            e.Property(c => c.CreditNoteNumber).HasMaxLength(30);
            e.Property(c => c.CreditNoteInvoiceNumber).HasMaxLength(64);
            e.Property(c => c.CreditNoteTaxRate).HasPrecision(7, 5);
            e.Property(c => c.CreditNoteTaxRegion).HasMaxLength(100);
            e.Property(c => c.PayPalRefundId).HasMaxLength(200);
        });

        // NewsLetter → AgentUser
        modelBuilder.Entity<NewsLetter>(e =>
        {
            e.HasOne(n => n.AgentUser)
             .WithMany(u => u.NewsLetters)
             .HasForeignKey(n => n.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // NewsLetterArticle → NewsLetter
        modelBuilder.Entity<NewsLetterArticle>(e =>
        {
            e.HasOne(a => a.NewsLetter)
             .WithMany(n => n.Articles)
             .HasForeignKey(a => a.NewsLetterId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NewsLetterRecipient>(e =>
        {
            e.HasIndex(r => new { r.NewsLetterId, r.Email });
            e.HasIndex(r => r.NewsLetterSendId);
            e.HasIndex(r => r.SendGridMessageId);
            e.HasIndex(r => r.UnsubscribeToken);
            e.Property(r => r.Email).HasMaxLength(200).IsRequired();
            e.Property(r => r.RecipientName).HasMaxLength(160);
            e.Property(r => r.SendGridMessageId).HasMaxLength(200);
            e.Property(r => r.UnsubscribeToken).HasMaxLength(80);
            e.Property(r => r.LastEvent).HasMaxLength(80);
            e.Property(r => r.FailureReason).HasMaxLength(1000);

            e.HasOne(r => r.NewsLetter)
             .WithMany(n => n.Recipients)
             .HasForeignKey(r => r.NewsLetterId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(r => r.NewsLetterSend)
             .WithMany(s => s.Recipients)
             .HasForeignKey(r => r.NewsLetterSendId)
             .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(r => r.Client)
             .WithMany()
             .HasForeignKey(r => r.ClientId)
             .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<NewsLetterSend>(e =>
        {
            e.HasIndex(s => new { s.AgentUserId, s.ScheduledAt });
            e.HasIndex(s => s.ClientCategoryId);
            e.HasIndex(s => s.ClientId);
            e.Property(s => s.AudienceLabel).HasMaxLength(200).IsRequired();

            e.HasOne(s => s.NewsLetter)
             .WithMany(n => n.Sends)
             .HasForeignKey(s => s.NewsLetterId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(s => s.AgentUser)
             .WithMany()
             .HasForeignKey(s => s.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(s => s.ClientCategory)
             .WithMany()
             .HasForeignKey(s => s.ClientCategoryId)
             .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(s => s.Client)
             .WithMany()
             .HasForeignKey(s => s.ClientId)
             .OnDelete(DeleteBehavior.SetNull);
        });

        // DripCampaign → Steps
        // 784: rows written without the column (a hand-made INSERT, an older writer) are dates that repeat.
        modelBuilder.Entity<ClientLifeEvent>(e => e.Property(l => l.ComesOnce).HasDefaultValue(false));

        modelBuilder.Entity<DripCampaignEnrollment>(e => e.Property(x => x.DocumentRequestNote).HasMaxLength(200).HasDefaultValue(string.Empty));   // 797

        modelBuilder.Entity<DripCampaign>(e =>
        {
            e.Property(d => d.LibraryKey).HasMaxLength(60);   // 764: as StartupSchemaRepair makes it
            // 797: as StartupSchemaRepair makes them; a row written without them is a campaign that sends no request.
            e.Property(d => d.DocumentRequestOn).HasDefaultValue(false);
            e.Property(d => d.DocumentRequestTitle).HasMaxLength(160).HasDefaultValue(string.Empty);
            e.HasMany(d => d.Steps)
             .WithOne(s => s.DripCampaign)
             .HasForeignKey(s => s.DripCampaignId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasMany(d => d.Enrollments)
             .WithOne(s => s.DripCampaign)
             .HasForeignKey(s => s.DripCampaignId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DripCampaignEnrollment>(e =>
        {
            e.HasIndex(x => new { x.AgentUserId, x.Status, x.NextSendAt });
            e.HasIndex(x => new { x.DripCampaignId, x.ClientId, x.Status });
            // 683 (audit 2026-11-26, W05-20): the unsubscribe link finds its enrollment by token; production's column is
            // varchar(80) (EnsureDripCampaignEnrollmentSchemaAsync), and an index needs the length here too.
            e.Property(x => x.UnsubscribeToken).HasMaxLength(80);
            e.HasIndex(x => x.UnsubscribeToken);
            e.Property(x => x.LastError).HasMaxLength(1000);

            e.HasOne(x => x.AgentUser)
             .WithMany()
             .HasForeignKey(x => x.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.Client)
             .WithMany()
             .HasForeignKey(x => x.ClientId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.ClientCategory)
             .WithMany()
             .HasForeignKey(x => x.ClientCategoryId)
             .OnDelete(DeleteBehavior.SetNull);
        });

        // BillingRule
        modelBuilder.Entity<BillingRule>(e =>
        {
            e.Property(r => r.MonthlyPrice).HasPrecision(10, 2);
            e.Property(r => r.QuarterlyPrice).HasPrecision(10, 2);
            e.Property(r => r.AnnualPrice).HasPrecision(10, 2);
            e.Property(r => r.SetupFee).HasPrecision(10, 2);
        });

        modelBuilder.Entity<PackageFeature>(e =>
        {
            e.HasIndex(f => new { f.BillingRuleId, f.FeatureCode }).IsUnique();
            e.Property(f => f.FeatureCode).HasMaxLength(120).IsRequired();
            e.Property(f => f.FeatureName).HasMaxLength(180).IsRequired();
            e.Property(f => f.LimitLabel).HasMaxLength(120);
            e.HasOne(f => f.BillingRule)
             .WithMany(r => r.Features)
             .HasForeignKey(f => f.BillingRuleId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TeamMember>(e =>
        {
            // Email is the login identifier and must be unique across ALL team members (login has no
            // way to know which agent a credential belongs to before authenticating).
            e.HasIndex(t => t.Email).IsUnique();
            e.Property(t => t.FullName).HasMaxLength(200).IsRequired();
            e.Property(t => t.Email).HasMaxLength(255).IsRequired();
            e.Property(t => t.PasswordHash).HasMaxLength(500).IsRequired();
            e.HasOne(t => t.AgentUser)
             .WithMany()
             .HasForeignKey(t => t.AgentUserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProvinceTaxRate>(e =>
        {
            e.HasIndex(t => t.ProvinceCode).IsUnique();
            e.Property(t => t.ProvinceCode).HasMaxLength(10).IsRequired();
            e.Property(t => t.ProvinceName).HasMaxLength(80).IsRequired();
            e.Property(t => t.TaxLabel).HasMaxLength(80).IsRequired();
            e.Property(t => t.Rate).HasPrecision(7, 5);
        });

        modelBuilder.Entity<WebsiteTemplate>(e =>
        {
            e.HasIndex(t => t.TemplateKey).IsUnique();
            e.Property(t => t.TemplateKey).HasMaxLength(80).IsRequired();
            e.Property(t => t.Name).HasMaxLength(120).IsRequired();
            e.Property(t => t.Description).HasMaxLength(500);
            e.Property(t => t.BusinessType).HasMaxLength(80);
            e.Property(t => t.PreviewImageUrl).HasMaxLength(500);
        });

        // Decision 44 (2026-12-06), 683 (B01-25): refunds, chargebacks and disputes PayPal reported on an adviser's
        // payment. No foreign keys on purpose: the row must outlive a deleted adviser, billing or invoice.
        modelBuilder.Entity<PayPalSaleReversal>(e =>
        {
            e.Property(r => r.Kind).HasMaxLength(20);
            e.Property(r => r.PayPalReference).HasMaxLength(100);
            e.Property(r => r.PayPalSaleId).HasMaxLength(100);
            e.Property(r => r.Currency).HasMaxLength(3);
            e.Property(r => r.ReviewedBy).HasMaxLength(100);
            e.Property(r => r.Amount).HasPrecision(10, 2);
            e.HasIndex(r => new { r.Kind, r.PayPalReference }).IsUnique();
            e.HasIndex(r => r.OccurredAt);
        });
    }
}
