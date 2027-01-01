using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Persistence;
using EgxGenesis.Themes;
using Npgsql;

namespace EgxGenesis.Modules.Audit;

/// <summary>The Admin-designed Email Approval layout (T11, user decision 2026-12-31): fixed
/// block types in Arabic and English, rendered to email-safe HTML plus a plain-text part by the
/// server only — the browser edits JSON, never markup (platform invariant). No business data
/// or variables reach the email (ADR-0037); the approval URL is injected by the platform at
/// send time and cannot be edited in the design.</summary>
public static class EmailDesigner
{
    public const string ApprovalKind = "email.approval";
    public const string EnrollmentKind = "email.enrollment";
    public const int MaxBlocksPerLanguage = 12;
    public const int MaxImageBytes = 256 * 1024;
    public const int MaxImagesBytesPerLanguage = 1024 * 1024;

    public const string ApprovalSubjectEn = "Document approval requested";
    public const string ApprovalSubjectAr = "طلب موافقة على مستند";
    public const string ApprovalNotificationEn = "You have an approval request waiting.";
    public const string ApprovalNotificationAr = "لديك طلب موافقة بانتظارك.";
    public const string EnrollmentSubjectEn = "Set up your document approval authenticator";
    public const string EnrollmentSubjectAr = "إعداد تطبيق المصادقة للموافقة على المستندات";
    public const string EnrollmentNotificationEn = "Your administrator started authenticator setup.";
    public const string EnrollmentNotificationAr = "بدأ مديرك إعداد تطبيق المصادقة.";
    public const string TestApprovalUrl = "https://example.invalid/approval";

    public static readonly string[] BlockTypes = ["logo", "heading", "text", "button", "divider", "footer"];

    /// <summary>The design document stored in email.email_designs: block lists per language and
    /// a five-colour palette (all text passes through the same contrast rule as ThemeTokens).</summary>
    public sealed record EmailDesignDocument(
        IReadOnlyDictionary<string, IReadOnlyList<EmailBlock>> Blocks,
        EmailColours Colours);

    public sealed record EmailBlock(string Type, string Text, EmailImage? Image);

    public sealed record EmailImage(string ContentType, string Base64);

    public sealed record EmailColours(
        string Background, string Text, string ButtonBackground, string ButtonText);

    /// <summary>Validates an Admin design. Every error names its block so the UI can point at
    /// it; unknown JSON fields are ignored (a schema is a whitelist, not a copy contract).</summary>
    public static IReadOnlyList<string> Validate(string documentJson)
    {
        var errors = new List<string>();
        EmailDesignDocument? document;
        try
        {
            document = Parse(documentJson);
        }
        catch (ArgumentException exception)
        {
            return [exception.Message];
        }
        if (document is null) return ["document is not a design JSON object."];

        foreach (var language in new[] { "ar", "en" })
        {
            if (!document.Blocks.TryGetValue(language, out var blocks) || blocks.Count == 0)
            {
                errors.Add($"{language}: at least one block is required.");
                continue;
            }
            if (blocks.Count > MaxBlocksPerLanguage)
                errors.Add($"{language}: {blocks.Count} blocks exceeds the {MaxBlocksPerLanguage} block limit.");

            var buttons = blocks.Where(block => block.Type == "button").ToList();
            if (buttons.Count == 0)
                errors.Add($"{language}: the approval-link button block is required.");
            if (buttons.Count > 1)
                errors.Add($"{language}: only one approval-link button block is allowed.");

            var imagesBytes = 0;
            foreach (var block in blocks)
            {
                if (!BlockTypes.Contains(block.Type, StringComparer.Ordinal))
                {
                    errors.Add($"{language}: unknown block type '{block.Type}'.");
                    continue;
                }
                var cap = block.Type switch
                {
                    "heading" => 100, "text" => 200, "footer" => 250, "button" => 100, _ => 0,
                };
                if (cap > 0 && block.Text.Length > cap)
                    errors.Add($"{language} {block.Type}: {block.Text.Length} characters exceeds the {cap} limit.");
                if (block.Type == "button" && string.IsNullOrWhiteSpace(block.Text))
                    errors.Add($"{language} button: the label is required.");

                if (block.Image is { } image)
                {
                    var bytes = DecodeImage(image, errors, $"{language} {block.Type}");
                    if (bytes is not null)
                    {
                        imagesBytes += bytes.Value;
                        if (bytes.Value > MaxImageBytes)
                            errors.Add($"{language} {block.Type}: image exceeds the {MaxImageBytes / 1024} KB limit.");
                    }
                }
                else if (block.Type == "logo")
                {
                    errors.Add($"{language} logo: an image is required.");
                }
            }
            if (imagesBytes > MaxImagesBytesPerLanguage)
                errors.Add($"{language}: images exceed the {MaxImagesBytesPerLanguage / 1024} KB total limit.");
        }

        var colours = document.Colours;
        foreach (var (foreground, background, label) in new[]
        {
            (colours.Text, colours.Background, "text/background"),
            (colours.ButtonText, colours.ButtonBackground, "button text/button"),
        })
        {
            if (!IsHex(foreground) || !IsHex(background))
            {
                errors.Add($"{label}: colours must be #RGB or #RRGGBB hex values.");
                continue;
            }
            if (ThemeTokens.ContrastRatio(foreground, background) < 4.5)
                errors.Add($"{label}: contrast is below WCAG 2.2 AA 4.5:1.");
        }
        return errors;
    }

    /// <summary>Renders one language. All Admin text is HTML-encoded here — the renderer is the
    /// only HTML producer. The button anchor is the only place the approval URL appears.</summary>
    public static (string Html, string Text, IReadOnlyList<RelayImage> Images) Render(
        EmailDesignDocument document, string approvalUrl, string language)
    {
        var blocks = document.Blocks[language];
        var rtl = language == "ar";
        var images = new List<RelayImage>();
        var html = new StringBuilder();
        var text = new StringBuilder();
        html.Append("<!doctype html><html lang=\"").Append(language).Append("\" dir=\"")
            .Append(rtl ? "rtl" : "ltr").Append("\"><body><table role=\"presentation\" width=\"100%\"")
            .Append(" cellpadding=\"0\" cellspacing=\"0\" style=\"background-color:")
            .Append(WebUtility.HtmlEncode(document.Colours.Background)).Append("\"><tr><td align=\"center\">")
            .Append("<table role=\"presentation\" width=\"600\" cellpadding=\"16\" cellspacing=\"0\">");

        foreach (var block in blocks)
        {
            switch (block.Type)
            {
                case "logo":
                    var image = block.Image!;
                    var bytes = Convert.FromBase64String(image.Base64);
                    var contentId = $"egx-block-{images.Count}";
                    images.Add(new RelayImage(contentId, image.ContentType, bytes));
                    html.Append("<tr><td align=\"center\"><img src=\"cid:").Append(contentId)
                        .Append("\" alt=\"\" width=\"200\"/></td></tr>");
                    text.Append("[image]\n\n");
                    break;
                case "heading":
                    html.Append("<tr><td><h1 style=\"color:").Append(WebUtility.HtmlEncode(document.Colours.Text))
                        .Append(";font-size:22px;margin:0 0 12px 0\">")
                        .Append(EncodeWithBreaks(block.Text)).Append("</h1></td></tr>");
                    text.Append(block.Text).Append("\n\n");
                    break;
                case "text":
                    html.Append("<tr><td style=\"color:").Append(WebUtility.HtmlEncode(document.Colours.Text))
                        .Append(";font-size:15px;line-height:1.6\">")
                        .Append(EncodeWithBreaks(block.Text)).Append("</td></tr>");
                    text.Append(block.Text).Append("\n\n");
                    break;
                case "button":
                    html.Append("<tr><td align=\"center\" style=\"padding:20px 0\"><a href=\"")
                        .Append(WebUtility.HtmlEncode(approvalUrl)).Append("\" style=\"background-color:")
                        .Append(WebUtility.HtmlEncode(document.Colours.ButtonBackground)).Append(";color:")
                        .Append(WebUtility.HtmlEncode(document.Colours.ButtonText))
                        .Append(";padding:12px 28px;text-decoration:none;display:inline-block;font-size:16px\">")
                        .Append(EncodeWithBreaks(block.Text)).Append("</a></td></tr>");
                    text.Append(block.Text).Append("\n").Append(approvalUrl).Append("\n\n");
                    break;
                case "divider":
                    html.Append("<tr><td style=\"padding:8px 0\"><hr style=\"border:none;border-top:1px solid #cccccc\"/></td></tr>");
                    text.Append("---\n\n");
                    break;
                case "footer":
                    html.Append("<tr><td style=\"color:").Append(WebUtility.HtmlEncode(document.Colours.Text))
                        .Append(";font-size:12px\">").Append(EncodeWithBreaks(block.Text)).Append("</td></tr>");
                    text.Append(block.Text).Append('\n');
                    break;
            }
        }

        html.Append("</table></td></tr></table></body></html>");
        return (html.ToString(), text.ToString().TrimEnd(), images);
    }

    /// <summary>The layout used until an Admin publishes one, in both languages.</summary>
    public static EmailDesignDocument DefaultDocument() => new(
        new Dictionary<string, IReadOnlyList<EmailBlock>>(StringComparer.Ordinal)
        {
            ["en"] =
            [
                new EmailBlock("heading", "Document approval requested", null),
                new EmailBlock("text",
                    "A document is waiting for your review and signature. Open the secure page to review and sign.",
                    null),
                new EmailBlock("button", "Review and sign", null),
                new EmailBlock("footer",
                    "This message was sent by EGX Genesis. The link is personal and for one-time use.", null),
            ],
            ["ar"] =
            [
                new EmailBlock("heading", "طلب موافقة على مستند", null),
                new EmailBlock("text",
                    "يوجد مستند بانتظار مراجعتك وتوقيعك. افتح الصفحة الآمنة للمراجعة والتوقيع.", null),
                new EmailBlock("button", "راجع ووقّع", null),
                new EmailBlock("footer", "أرسلت هذه الرسالة منصة EGX Genesis. الرابط شخصي وللاستخدام مرة واحدة.", null),
            ],
        },
        new EmailColours("#ffffff", "#1f2937", "#0f766e", "#ffffff"));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string Serialize(EmailDesignDocument document) => JsonSerializer.Serialize(document, JsonOptions);

    public static EmailDesignDocument Parse(string json)
    {
        using var element = JsonDocument.Parse(json);
        var root = element.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("document is not a design JSON object.");
        var coloursElement = Required(root, "colours");
        var colours = new EmailColours(
            RequiredString(coloursElement, "background"), RequiredString(coloursElement, "text"),
            RequiredString(coloursElement, "buttonBackground"), RequiredString(coloursElement, "buttonText"));
        var blocks = new Dictionary<string, IReadOnlyList<EmailBlock>>(StringComparer.Ordinal);
        foreach (var language in new[] { "ar", "en" })
        {
            if (!root.TryGetProperty("blocks", out var byLanguage)
                || byLanguage.ValueKind != JsonValueKind.Object
                || !byLanguage.TryGetProperty(language, out var list)
                || list.ValueKind == JsonValueKind.Undefined)
            {
                blocks[language] = [];
                continue;
            }
            if (list.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"document blocks '{language}' must be an array.");
            var parsed = new List<EmailBlock>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"document blocks '{language}' must contain objects.");
                var type = RequiredString(item, "type");
                var text = item.TryGetProperty("text", out var textElement)
                    && textElement.ValueKind == JsonValueKind.String
                    ? textElement.GetString() ?? "" : "";
                EmailImage? image = null;
                if (item.TryGetProperty("image", out var imageElement)
                    && imageElement.ValueKind == JsonValueKind.Object)
                {
                    image = new EmailImage(
                        RequiredString(imageElement, "contentType"),
                        RequiredString(imageElement, "base64"));
                }
                parsed.Add(new EmailBlock(type, text, image));
            }
            blocks[language] = parsed;
        }
        return new EmailDesignDocument(blocks, colours);

        static JsonElement Required(JsonElement owner, string name) =>
            owner.ValueKind == JsonValueKind.Object
                ? owner.TryGetProperty(name, out var value) ? value
                    : throw new ArgumentException($"document is missing '{name}'.")
                : throw new ArgumentException("document sections must be JSON objects.");
        static string RequiredString(JsonElement owner, string name) =>
            Required(owner, name).ValueKind == JsonValueKind.String
                ? Required(owner, name).GetString() ?? ""
                : throw new ArgumentException($"document field '{name}' must be a string.");
    }

    private static int? DecodeImage(EmailImage image, List<string> errors, string where)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(image.Base64);
        }
        catch (FormatException)
        {
            errors.Add($"{where}: image is not valid base64.");
            return null;
        }
        var png = image.ContentType == "image/png" && bytes.AsSpan().StartsWith(PngMagic);
        var jpeg = image.ContentType == "image/jpeg" && bytes.AsSpan().StartsWith(JpegMagic);
        if (!png && !jpeg)
            errors.Add($"{where}: only PNG and JPEG images are allowed.");
        return bytes.Length;
    }

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];

    private static bool IsHex(string value) =>
        value.Length is 4 or 7 && value[0] == '#'
        && value.Skip(1).All(character => Uri.IsHexDigit(character));

    private static string EncodeWithBreaks(string value) =>
        string.Join("<br/>", WebUtility.HtmlEncode(value).Split('\n'));
}

/// <summary>Stores the Admin design: one Draft and one Published row (email.email_designs).
/// Validation runs here too, so every write path enforces the caps and block rules. Writes go
/// through <see cref="UpsertAsync"/> on the CALLER's connection so the design change and its
/// audit row commit or roll back together (T17: a published design must never serve without
/// its audit record).</summary>
public sealed class EmailDesignStore(Func<string> connectionString)
{
    public sealed record DesignRow(string Status, string Document, DateTimeOffset UpdatedAt);

    public async Task<IReadOnlyList<DesignRow>> GetAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT status, document::text, updated_at FROM email.email_designs
            WHERE status IN ('Draft', 'Published')
            ORDER BY status
            """, connection);
        var rows = new List<DesignRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new DesignRow(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2)));
        return rows;
    }

    public async Task UpsertAsync(string status, string documentJson, Guid actorId,
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var errors = EmailDesigner.Validate(documentJson);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(' ', errors), nameof(documentJson));
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO email.email_designs (status, document, updated_by)
            VALUES ($1, $2::jsonb, $3)
            ON CONFLICT ((status)) DO UPDATE
            SET document = EXCLUDED.document, updated_by = EXCLUDED.updated_by,
                updated_at = now(), version = email.email_designs.version + 1
            """, connection);
        command.Parameters.AddWithValue(status);
        command.Parameters.AddWithValue(documentJson);
        command.Parameters.AddWithValue(actorId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>The render-and-send seam T9 calls for the approval email (docs/design/email-designer.md):
/// renders the published design (or the default layout), seals the result for the outbox, and
/// enqueues one durable delivery in the CALLER's Application transaction (ADR-0053). The
/// single-use approval URL lives only inside the sealed delivery row (cleared when Sent) and
/// in the SMTP exchange — never in audit rows or logs.</summary>
public sealed class ApprovalEmailSender(
    Func<string> connectionString, IOutbox outbox, ISecretStore secrets, string deliveryKeySecret)
{
    public async Task SendApprovalEmailAsync(Guid approverUserId, string approvalUrl, string language,
        CancellationToken cancellationToken = default, Guid? approvalTokenId = null)
    {
        if (approverUserId == Guid.Empty)
            throw new ArgumentException("An approver is required.", nameof(approverUserId));
        if (!Uri.TryCreate(approvalUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("An absolute https approval URL is required.", nameof(approvalUrl));
        if (language is not ("ar" or "en"))
            throw new ArgumentException("Language must be 'ar' or 'en'.", nameof(language));
        var scope = ApplicationScope.Current ?? throw new InvalidOperationException(
            "SendApprovalEmailAsync joins the caller's Application transaction (ADR-0053); " +
            "there is no active ApplicationScope.");

        var document = await LoadPublishedAsync(cancellationToken) ?? EmailDesigner.DefaultDocument();
        var (html, text, images) = EmailDesigner.Render(document, approvalUrl, language);
        var key = Convert.FromBase64String(
            (await secrets.ResolveAsync(deliveryKeySecret, cancellationToken)).Trim());
        if (key.Length != 32)
            throw new InvalidOperationException("The email delivery key secret must be 32 bytes (base64).");
        var deliveryId = Guid.NewGuid();
        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO email.email_deliveries
                (id, user_id, language, html_cipher, text_cipher, url_cipher, images_cipher, token_id)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            """, scope.Connection, scope.Transaction))
        {
            command.Parameters.AddWithValue(deliveryId);
            command.Parameters.AddWithValue(approverUserId);
            command.Parameters.AddWithValue(language);
            command.Parameters.AddWithValue(Sealed.Seal(key, html));
            command.Parameters.AddWithValue(Sealed.Seal(key, text));
            command.Parameters.AddWithValue(Sealed.Seal(key, approvalUrl));
            command.Parameters.AddWithValue(Sealed.Seal(key, JsonSerializer.Serialize(images)));
            command.Parameters.AddWithValue(approvalTokenId is { } tokenId ? tokenId : DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await outbox.Enqueue(EmailDesigner.ApprovalKind, new { userId = approverUserId, deliveryId }, null);
    }

    /// <summary>T23 (ADR-0061): seal the admin-assisted authenticator setup link (the approver's
    /// directory email is resolved only by the outbox worker) and enqueue it like an approval
    /// delivery. The link is single-use, expiring and bound to this enrollment revision.</summary>
    public async Task SendEnrollmentEmailAsync(Guid approverUserId, string setupUrl, string language,
        int setupRevision, CancellationToken cancellationToken = default)
    {
        if (approverUserId == Guid.Empty)
            throw new ArgumentException("An approver is required.", nameof(approverUserId));
        if (!Uri.TryCreate(setupUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("An absolute https setup URL is required.", nameof(setupUrl));
        if (language is not ("ar" or "en"))
            throw new ArgumentException("Language must be 'ar' or 'en'.", nameof(language));
        var scope = ApplicationScope.Current ?? throw new InvalidOperationException(
            "SendEnrollmentEmailAsync joins the caller's Application transaction (ADR-0053); " +
            "there is no active ApplicationScope.");
        var key = Convert.FromBase64String(
            (await secrets.ResolveAsync(deliveryKeySecret, cancellationToken)).Trim());
        if (key.Length != 32)
            throw new InvalidOperationException("The email delivery key secret must be 32 bytes (base64).");
        var (html, text) = EnrollmentContent(language, setupUrl);
        var deliveryId = Guid.NewGuid();
        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO email.email_deliveries
                (id, user_id, language, html_cipher, text_cipher, url_cipher, images_cipher,
                 purpose, setup_revision)
            VALUES ($1, $2, $3, $4, $5, $6, $7, 'enrollment', $8)
            """, scope.Connection, scope.Transaction))
        {
            command.Parameters.AddWithValue(deliveryId);
            command.Parameters.AddWithValue(approverUserId);
            command.Parameters.AddWithValue(language);
            command.Parameters.AddWithValue(Sealed.Seal(key, html));
            command.Parameters.AddWithValue(Sealed.Seal(key, text));
            command.Parameters.AddWithValue(Sealed.Seal(key, setupUrl));
            command.Parameters.AddWithValue(Sealed.Seal(key, "[]"));
            command.Parameters.AddWithValue(setupRevision);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await outbox.Enqueue(EmailDesigner.ApprovalKind, new { userId = approverUserId, deliveryId }, null);
    }

    private static (string Html, string Text) EnrollmentContent(string language, string setupUrl)
    {
        var ar = language == "ar";
        var direction = ar ? "rtl" : "ltr";
        var heading = ar ? "إعداد تطبيق المصادقة" : "Set up your authenticator";
        var body = ar
            ? "استخدم هذا الرابط لمرة واحدة لإعداد تطبيق المصادقة للموافقة على المستندات. لا تشارك هذا الرابط مع أحد."
            : "Use this single-use link to set up your authenticator for document approvals. Do not share this link.";
        var button = ar ? "إعداد تطبيق المصادقة" : "Set up authenticator";
        var encodedUrl = WebUtility.HtmlEncode(setupUrl);
        var html = $"<!doctype html><html lang=\"{language}\" dir=\"{direction}\"><body>" +
                   $"<h1>{WebUtility.HtmlEncode(heading)}</h1>" +
                   $"<p>{WebUtility.HtmlEncode(body)}</p>" +
                   $"<p><a href=\"{encodedUrl}\">{WebUtility.HtmlEncode(button)}</a></p></body></html>";
        var text = $"{heading}\n\n{body}\n\n{button}: {setupUrl}";
        return (html, text);
    }

    private async Task<EmailDesigner.EmailDesignDocument?> LoadPublishedAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT document::text FROM email.email_designs
            WHERE status = 'Published'
            ORDER BY updated_at DESC
            LIMIT 1
            """, connection);
        var json = await command.ExecuteScalarAsync(cancellationToken) as string;
        return json is null ? null : EmailDesigner.Parse(json);
    }
}

/// <summary>The outbox-worker's half of the approval delivery: reads and unseals one pending
/// delivery, and inside the acknowledge transaction marks it Sent and wipes the sealed
/// material (lead condition: the token URL never persists in clear text).</summary>
public sealed class ApprovalEmailDeliveries(
    Func<string> connectionString, ISecretStore secrets, string deliveryKeySecret)
{
    public sealed record ApprovalMail(
        Guid DeliveryId, string Language, string Html, string Text, string Url,
        IReadOnlyList<RelayImage> Images, Guid? TokenId = null, string Purpose = "approval",
        int? SetupRevision = null);

    public async Task<ApprovalMail?> ReadPendingAsync(Guid deliveryId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT language, html_cipher, text_cipher, url_cipher, images_cipher, token_id,
                   purpose, setup_revision
            FROM email.email_deliveries
            WHERE id = $1 AND state = 'Pending'
            """, connection);
        command.Parameters.AddWithValue(deliveryId);
        string language;
        string htmlCipher;
        string textCipher;
        string urlCipher;
        string imagesCipher;
        Guid? tokenId;
        string purpose;
        int? setupRevision;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            language = reader.GetString(0);
            htmlCipher = reader.GetString(1);
            textCipher = reader.GetString(2);
            urlCipher = reader.GetString(3);
            imagesCipher = reader.GetString(4);
            tokenId = reader.IsDBNull(5) ? null : reader.GetGuid(5);
            purpose = reader.GetString(6);
            setupRevision = reader.IsDBNull(7) ? null : reader.GetInt32(7);
        }
        var key = Convert.FromBase64String((await secrets.ResolveAsync(deliveryKeySecret, cancellationToken)).Trim());
        return new ApprovalMail(
            deliveryId, language,
            Sealed.Open(key, htmlCipher), Sealed.Open(key, textCipher),
            Sealed.Open(key, urlCipher),
            JsonSerializer.Deserialize<IReadOnlyList<RelayImage>>(Sealed.Open(key, imagesCipher))!,
            tokenId, purpose, setupRevision);
    }

    /// <summary>T23 (T21 item 7): lock the bound token row FIRST, then the delivery row, in the
    /// caller's transaction and recheck expiry with wall-clock. Reissue/supersession locks the
    /// same token row with its UPDATE, so a send and a reissue are serialized: either the
    /// reissue commits first (this returns false and nothing is sent) or the send completes
    /// while the link is still current and the reissue waits for it.</summary>
    public async Task<bool> LockForSendAsync(NpgsqlConnection connection, Guid deliveryId, Guid userId,
        Guid? tokenId, string purpose, int? setupRevision, CancellationToken cancellationToken)
    {
        if (purpose == "enrollment")
        {
            await using (var credential = new NpgsqlCommand(
                """
                SELECT user_id FROM email.approver_totp_credentials
                WHERE user_id = $1 AND enrollment_revision = $2
                  AND setup_hash IS NOT NULL AND setup_expires_at > clock_timestamp()
                  AND pending_secret_cipher IS NULL AND confirmed_at IS NULL
                  AND secret_cipher IS NULL
                FOR UPDATE
                """, connection))
            {
                credential.Parameters.AddWithValue(userId);
                credential.Parameters.AddWithValue(setupRevision ?? 0);
                if (await credential.ExecuteScalarAsync(cancellationToken) is not Guid) return false;
            }
            await using var setupDelivery = new NpgsqlCommand(
                """
                SELECT id FROM email.email_deliveries
                WHERE id = $1 AND user_id = $2 AND purpose = 'enrollment'
                  AND setup_revision = $3 AND state = 'Pending'
                FOR UPDATE
                """, connection);
            setupDelivery.Parameters.AddWithValue(deliveryId);
            setupDelivery.Parameters.AddWithValue(userId);
            setupDelivery.Parameters.AddWithValue(setupRevision ?? 0);
            return await setupDelivery.ExecuteScalarAsync(cancellationToken) is Guid;
        }
        if (tokenId is { } id)
        {
            await using (var token = new NpgsqlCommand(
                """
                SELECT id FROM email.approval_tokens
                WHERE id = $1 AND consumed_at IS NULL AND invalidated_at IS NULL
                  AND expires_at > clock_timestamp()
                FOR UPDATE
                """, connection))
            {
                token.Parameters.AddWithValue(id);
                if (await token.ExecuteScalarAsync(cancellationToken) is not Guid) return false;
            }
            await using var delivery = new NpgsqlCommand(
                """
                SELECT id FROM email.email_deliveries
                WHERE id = $1 AND token_id = $2 AND purpose = 'approval' AND state = 'Pending'
                FOR UPDATE
                """, connection);
            delivery.Parameters.AddWithValue(deliveryId);
            delivery.Parameters.AddWithValue(id);
            return await delivery.ExecuteScalarAsync(cancellationToken) is Guid;
        }
        await using var freeDelivery = new NpgsqlCommand(
            """
            SELECT id FROM email.email_deliveries
            WHERE id = $1 AND token_id IS NULL AND purpose = 'approval' AND state = 'Pending'
              AND created_at > clock_timestamp() - interval '72 hours'
            FOR UPDATE
            """, connection);
        freeDelivery.Parameters.AddWithValue(deliveryId);
        return await freeDelivery.ExecuteScalarAsync(cancellationToken) is Guid;
    }

    /// <summary>Fails and wipes a delivery that lost the send race, and fails its outbox
    /// message, inside the caller's transaction.</summary>
    public async Task FailSendAsync(Guid outboxMessageId, Guid deliveryId, NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var wipe = new NpgsqlCommand(
            """
            UPDATE email.email_deliveries
            SET state = 'Failed', html_cipher = NULL, text_cipher = NULL, url_cipher = NULL,
                images_cipher = NULL
            WHERE id = $1 AND state = 'Pending'
            """, connection))
        {
            wipe.Parameters.AddWithValue(deliveryId);
            await wipe.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var failed = new NpgsqlCommand(
            "UPDATE audit.outbox_messages SET state = 'Failed', attempts = attempts + 1, claimed_at = NULL WHERE id = $1",
            connection);
        failed.Parameters.AddWithValue(outboxMessageId);
        await failed.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Marks the outbox message and the delivery Sent in the caller's transaction and
    /// clears every sealed field, so the token URL and rendered mail are gone once delivered.
    /// The connection is the worker's scoped one; Npgsql enlists the commands on its current
    /// transaction.</summary>
    public async Task MarkSentAsync(Guid outboxMessageId, Guid applicationId, Guid userId, Guid deliveryId,
        NpgsqlConnection connection, CancellationToken cancellationToken, string purpose = "approval")
    {
        await using (var wipe = new NpgsqlCommand(
            """
            UPDATE email.email_deliveries
            SET state = 'Sent', sent_at = now(), html_cipher = NULL, text_cipher = NULL,
                url_cipher = NULL, images_cipher = NULL
            WHERE id = $1 AND state = 'Pending'
            """, connection))
        {
            wipe.Parameters.AddWithValue(deliveryId);
            if (await wipe.ExecuteNonQueryAsync(cancellationToken) == 0)
                throw new InvalidOperationException($"Approval delivery {deliveryId} is not pending.");
        }
        var enrollment = purpose == "enrollment";
        await using (var notify = new NpgsqlCommand(
            """
            INSERT INTO audit.notifications
                (application_id, user_id, outbox_message_id, kind, message_ar, message_en, link)
            VALUES ($1, $2, $3, $4, $5, $6, '/')
            """, connection))
        {
            notify.Parameters.AddWithValue(applicationId);
            notify.Parameters.AddWithValue(userId);
            notify.Parameters.AddWithValue(outboxMessageId);
            notify.Parameters.AddWithValue(enrollment
                ? EmailDesigner.EnrollmentKind : EmailDesigner.ApprovalKind);
            notify.Parameters.AddWithValue(enrollment
                ? EmailDesigner.EnrollmentNotificationAr : EmailDesigner.ApprovalNotificationAr);
            notify.Parameters.AddWithValue(enrollment
                ? EmailDesigner.EnrollmentNotificationEn : EmailDesigner.ApprovalNotificationEn);
            await notify.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var sent = new NpgsqlCommand(
            "UPDATE audit.outbox_messages SET state = 'Sent', sent_at = now(), claimed_at = NULL WHERE id = $1",
            connection);
        sent.Parameters.AddWithValue(outboxMessageId);
        await sent.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>AES-256-GCM with a random 12-byte nonce prefixed to the ciphertext; one key
/// (32 bytes) comes from the secret store by reference and never persists anywhere.</summary>
public static class Sealed
{
    public static string Seal(byte[] key, string plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, tag.Length))
            aes.Encrypt(nonce, plain, cipher, tag);
        return Convert.ToBase64String([.. nonce, .. cipher, .. tag]);
    }

    public static string Open(byte[] key, string sealedValue)
    {
        var packed = Convert.FromBase64String(sealedValue);
        if (packed.Length < 12 + 16)
            throw new InvalidOperationException("Sealed value is truncated.");
        var nonce = packed.AsSpan(0, 12);
        var tag = packed.AsSpan(packed.Length - 16);
        var cipher = packed.AsSpan(12, packed.Length - 12 - 16);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, tag.Length);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}
