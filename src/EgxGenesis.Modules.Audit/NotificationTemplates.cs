namespace EgxGenesis.Modules.Audit;

/// <summary>The nine notification kinds (ADR-0037, #82, #242) in Arabic and English. Only
/// <c>applicationName</c>, <c>link</c> and the control fields <c>language</c>,
/// <c>escalated</c> and <c>outcome</c> are read: every other payload key is ignored, so a
/// Business Record value can never reach an email or the in-app list. The relative
/// <c>link</c> is stored beside the message and needs a login to follow.</summary>
public static class NotificationTemplates
{
    public const string TaskAssigned = "task.assigned";
    public const string TaskQueued = "task.queued";
    public const string TaskReturned = "task.returned";
    public const string TaskReminder = "task.reminder";
    public const string IncidentOpened = "incident.opened";
    public const string DraftReview = "draft.review";
    public const string RequestFinished = "request.finished";
    public const string PartnerInvited = "partner.invited";
    public const string AccessReviewReminder = "access_review.reminder";

    public static string Render(string kind, string language, IReadOnlyDictionary<string, string> payload)
    {
        var arabic = string.Equals(language, "ar", StringComparison.OrdinalIgnoreCase);
        var application = payload.TryGetValue("applicationName", out var name) ? name?.Trim() : null;
        var app = string.IsNullOrWhiteSpace(application) ? null : application;
        var escalated = payload.TryGetValue("escalated", out var flag)
            && string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
        var returned = payload.TryGetValue("outcome", out var outcome)
            && string.Equals(outcome, "returned", StringComparison.OrdinalIgnoreCase);

        return (kind, arabic) switch
        {
            (TaskAssigned, false) => App("You have a new task", app, "."),
            (TaskAssigned, true) => App("لديك مهمة جديدة", app, "."),
            (TaskQueued, false) => App("A new task is waiting in the queue", app, "."),
            (TaskQueued, true) => App("توجد مهمة جديدة في قائمة الانتظار", app, "."),
            (TaskReturned, false) => App("A reviewer returned your task", app, "."),
            (TaskReturned, true) => App("أعاد المراجع مهمتك", app, "."),
            (TaskReminder, false) when escalated => App("A task assigned to you was escalated", app, "."),
            (TaskReminder, true) when escalated => App("تم تصعيد مهمة مكلف بها", app, "."),
            (TaskReminder, false) => App("A task assigned to you is due", app, "."),
            (TaskReminder, true) => App("اقترب موعد مهمة مكلف بها", app, "."),
            (IncidentOpened, false) => App("An Incident was opened", app, "."),
            (IncidentOpened, true) => App("فُتح حادث", app, "."),
            (DraftReview, false) when returned => App("A Draft was returned to you", app, "."),
            (DraftReview, true) when returned => App("أُعيدت إليك مسودة", app, "."),
            (DraftReview, false) => App("A Draft is waiting for your review", app, "."),
            (DraftReview, true) => App("توجد مسودة بانتظار مراجعتك", app, "."),
            (RequestFinished, false) => App("Your request has finished", app, "."),
            (RequestFinished, true) => App("اكتمل طلبك", app, "."),
            (PartnerInvited, false) => App("You were invited", app, "."),
            (PartnerInvited, true) => App("تمت دعوتك", app, "."),
            (AccessReviewReminder, false) => App("Your Partner access review is due", app, "."),
            (AccessReviewReminder, true) => App("حان موعد مراجعة وصول الشريك", app, "."),
            _ => throw new ArgumentException($"Unknown notification kind '{kind}'.", nameof(kind)),
        };
    }

    // The Arabic sentence puts the Application inside the clause, so both languages end the
    // same way: the sentence, then the relative link that requires a login.
    private static string App(string sentence, string? application, string fullStop) =>
        string.IsNullOrWhiteSpace(application)
            ? sentence + fullStop
            : $"{sentence} · {application}{fullStop}";
}
