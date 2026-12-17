namespace EgxGenesis.Api;

/// <summary>#402: the per-Application Swagger page loads only these local assets (ADR-0050).</summary>
internal static class RuntimeDocsAssets
{
    public const string InitScript =
        """
        (function () {
            var el = document.getElementById('swagger-ui');
            SwaggerUIBundle({
                url: el.dataset.url,
                dom_id: '#swagger-ui',
                deepLinking: true,
                persistAuthorization: true,
                validatorUrl: null,
                presets: [SwaggerUIBundle.presets.apis, SwaggerUIStandalonePreset],
                layout: 'StandaloneLayout'
            });
        })();
        """;

    // Genesis tokens (#105, #360) mapped onto Swagger UI. The page is standalone, so light and
    // dark come from prefers-color-scheme, matching the profile/login pages.
    public const string Css =
        """
        :root {
          color-scheme: light dark;
          --background: #f8fafc;
          --foreground: #0f172a;
          --card: #ffffff;
          --card-foreground: #0f172a;
          --popover: #ffffff;
          --primary: #0f766e;
          --primary-foreground: #ffffff;
          --primary-soft: rgba(15, 118, 110, 0.08);
          --primary-border: rgba(15, 118, 110, 0.24);
          --gold: #86600f;
          --gold-soft: rgba(180, 134, 43, 0.11);
          --gold-border: rgba(180, 134, 43, 0.34);
          --secondary: #f1f5f9;
          --secondary-foreground: #0f172a;
          --muted: #f1f5f9;
          --muted-foreground: #475569;
          --accent: #ccfbf1;
          --accent-foreground: #115e59;
          --destructive: #b91c1c;
          --destructive-soft: #fef2f2;
          --destructive-fg: #7f1d1d;
          --destructive-border: rgba(185, 28, 28, 0.28);
          --border: #e2e8f0;
          --control-border: #cbd5e1;
          --input-bg: #ffffff;
          --ring: #0f766e;
          --radius: 0.625rem;
          --card-radius: 1rem;
          --shadow-xs: 0 1px 2px rgba(15, 23, 42, 0.04);
          --shadow-elevated: 0 4px 12px -2px rgba(15, 23, 42, 0.08), 0 24px 48px -16px rgba(15, 23, 42, 0.16);
          --font-sans: 'Noto Sans Arabic', ui-sans-serif, system-ui, "Segoe UI", sans-serif;
        }

        @media (prefers-color-scheme: dark) {
          :root {
            --background: #0b1220;
            --foreground: #f8fafc;
            --card: #111a2b;
            --card-foreground: #f8fafc;
            --popover: #142033;
            --primary: #2dd4bf;
            --primary-foreground: #09131f;
            --primary-soft: rgba(45, 212, 191, 0.12);
            --primary-border: rgba(45, 212, 191, 0.28);
            --gold: #e5b95c;
            --gold-soft: rgba(229, 185, 92, 0.14);
            --gold-border: rgba(229, 185, 92, 0.34);
            --secondary: #182438;
            --secondary-foreground: #f8fafc;
            --muted: #182438;
            --muted-foreground: #cbd5e1;
            --accent: #134e4a;
            --accent-foreground: #ccfbf1;
            --destructive: #f87171;
            --destructive-soft: rgba(185, 28, 28, 0.2);
            --destructive-fg: #fecaca;
            --destructive-border: rgba(248, 113, 113, 0.36);
            --border: rgba(148, 163, 184, 0.18);
            --control-border: rgba(148, 163, 184, 0.3);
            --input-bg: #0b1220;
            --ring: #2dd4bf;
            --shadow-xs: 0 1px 2px rgba(2, 6, 23, 0.45);
            --shadow-elevated: 0 8px 24px -4px rgba(2, 6, 23, 0.55), 0 32px 64px -20px rgba(2, 6, 23, 0.82);
          }
        }

        html, body {
          margin: 0;
          background: var(--background);
          color: var(--foreground);
          font-family: var(--font-sans);
          -webkit-font-smoothing: antialiased;
        }

        /* One Application per page: no spec picker or stock Swagger branding. */
        .swagger-ui .topbar { display: none; }

        .swagger-ui {
          color: var(--foreground);
          font-family: var(--font-sans);
        }

        .swagger-ui .wrapper {
          max-width: 1100px;
          padding: 0 24px;
        }

        .swagger-ui .info {
          margin: 32px 0 24px;
        }

        .swagger-ui .info .title {
          color: var(--foreground);
          font-family: var(--font-sans);
          font-size: 1.75rem;
          font-weight: 700;
          letter-spacing: -0.018em;
        }

        .swagger-ui .info .title small,
        .swagger-ui .info .title small pre,
        .swagger-ui .info .base-url,
        .swagger-ui .info p,
        .swagger-ui .info li,
        .swagger-ui .opblock-tag,
        .swagger-ui .opblock-tag small,
        .swagger-ui .opblock-summary-description,
        .swagger-ui .opblock-description-wrapper p,
        .swagger-ui .parameter__name,
        .swagger-ui .parameters-col_description,
        .swagger-ui .response-col_status,
        .swagger-ui .response-col_description,
        .swagger-ui .model-title,
        .swagger-ui .model,
        .swagger-ui .tab li,
        .swagger-ui .renderedMarkdown {
          color: var(--foreground);
          font-family: var(--font-sans);
        }

        .swagger-ui .info .title small,
        .swagger-ui .info .title small.version-stamp {
          background: var(--primary-soft);
          border: 1px solid var(--primary-border);
          border-radius: 999px;
          color: var(--primary);
          padding: 2px 8px;
        }

        .swagger-ui .info .title small pre,
        .swagger-ui .info .title small.version-stamp pre {
          background: transparent;
          color: var(--primary);
        }

        .swagger-ui .info a,
        .swagger-ui .info .link {
          color: var(--primary);
        }

        .swagger-ui .scheme-container {
          background: var(--background);
          border-bottom: 1px solid var(--border);
          box-shadow: none;
          padding: 16px 0;
        }

        .swagger-ui .opblock-tag {
          border-bottom: 1px solid var(--border);
          color: var(--foreground);
          font-size: 1.05rem;
          font-weight: 600;
        }

        .swagger-ui .opblock-tag,
        .swagger-ui .opblock-tag a,
        .swagger-ui .opblock-tag button,
        .swagger-ui .opblock-tag span {
          color: var(--foreground);
        }

        .swagger-ui .opblock-tag svg {
          fill: var(--muted-foreground);
        }

        .swagger-ui .opblock {
          background: var(--card);
          border: 1px solid var(--border);
          border-radius: var(--card-radius);
          box-shadow: var(--shadow-xs);
          margin: 0 0 14px;
        }

        .swagger-ui .opblock .opblock-summary {
          border-bottom: none;
          padding: 8px 12px;
        }

        .swagger-ui .opblock .opblock-summary-method {
          border-radius: calc(var(--radius) - 2px);
          font-family: var(--font-sans);
          font-weight: 700;
          min-width: 72px;
        }

        .swagger-ui .opblock.opblock-get .opblock-summary-method { background: var(--primary); color: var(--primary-foreground); }
        .swagger-ui .opblock.opblock-post .opblock-summary-method { background: var(--gold); color: #ffffff; }
        .swagger-ui .opblock.opblock-put .opblock-summary-method,
        .swagger-ui .opblock.opblock-patch .opblock-summary-method { background: var(--gold); color: #ffffff; }
        .swagger-ui .opblock.opblock-delete .opblock-summary-method { background: var(--destructive); color: #ffffff; }

        .swagger-ui .opblock.opblock-get,
        .swagger-ui .opblock.opblock-post,
        .swagger-ui .opblock.opblock-put,
        .swagger-ui .opblock.opblock-patch,
        .swagger-ui .opblock.opblock-delete {
          background: var(--card);
          border-color: var(--border);
        }

        .swagger-ui .opblock .opblock-summary-path,
        .swagger-ui .opblock .opblock-summary-path__deprecated {
          color: var(--foreground);
          font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
          font-weight: 600;
        }

        .swagger-ui .opblock-body {
          background: var(--card);
          border-top: 1px solid var(--border);
        }

        .swagger-ui .opblock-body pre,
        .swagger-ui .microlight,
        .swagger-ui .highlight-code,
        .swagger-ui .model-box,
        .swagger-ui .model-example,
        .swagger-ui pre.example {
          background: var(--muted);
          border-radius: var(--radius);
          color: var(--foreground);
        }

        .swagger-ui .highlight-code {
          padding: 8px 12px;
        }

        .swagger-ui .btn {
          border-color: var(--control-border);
          border-radius: var(--radius);
          background: var(--card);
          color: var(--card-foreground);
          box-shadow: none;
          font-family: var(--font-sans);
          font-weight: 600;
        }

        .swagger-ui .btn:hover {
          border-color: var(--ring);
          background: var(--secondary);
        }

        .swagger-ui .btn.authorize,
        .swagger-ui .btn.execute {
          background: var(--primary);
          border-color: var(--primary);
          color: var(--primary-foreground);
        }

        .swagger-ui .btn.authorize svg,
        .swagger-ui .btn.execute svg {
          fill: currentColor;
        }

        .swagger-ui .btn.authorize:hover,
        .swagger-ui .btn.execute:hover {
          background: var(--primary);
          filter: brightness(1.05);
        }

        .swagger-ui .btn.authorize.unlocked {
          border-color: var(--primary-border);
          background: var(--primary-soft);
          color: var(--primary);
        }

        .swagger-ui .btn.cancel {
          background: transparent;
          border-color: var(--destructive-border);
          color: var(--destructive);
        }

        .swagger-ui .authorization__btn {
          color: var(--muted-foreground);
        }

        .swagger-ui input[type=email],
        .swagger-ui input[type=file],
        .swagger-ui input[type=password],
        .swagger-ui input[type=search],
        .swagger-ui input[type=text],
        .swagger-ui textarea,
        .swagger-ui select {
          background: var(--input-bg);
          border: 1px solid var(--control-border);
          border-radius: var(--radius);
          color: var(--foreground);
          font-family: var(--font-sans);
        }

        .swagger-ui input:focus,
        .swagger-ui textarea:focus,
        .swagger-ui select:focus,
        .swagger-ui button:focus-visible,
        .swagger-ui a:focus-visible {
          outline: 2px solid var(--ring);
          outline-offset: 2px;
        }

        .swagger-ui .table-container,
        .swagger-ui .parameters-col_description,
        .swagger-ui .responses-table {
          background: transparent;
          color: var(--foreground);
        }

        .swagger-ui table thead tr th,
        .swagger-ui table thead tr td {
          border-bottom: 1px solid var(--border);
          color: var(--muted-foreground);
          font-weight: 600;
        }

        .swagger-ui table tbody tr td {
          border-bottom: 1px solid var(--border);
        }

        .swagger-ui .dialog-ux .backdrop-ux {
          background: rgba(2, 6, 23, 0.56);
        }

        .swagger-ui .dialog-ux .modal-ux {
          background: var(--popover);
          border: 1px solid var(--border);
          border-radius: var(--card-radius);
          box-shadow: var(--shadow-elevated);
          color: var(--foreground);
        }

        .swagger-ui .dialog-ux .modal-ux-header {
          border-bottom: 1px solid var(--border);
        }

        .swagger-ui .dialog-ux .modal-ux-header h3,
        .swagger-ui .dialog-ux .modal-ux-content h4,
        .swagger-ui .dialog-ux .modal-ux-content p,
        .swagger-ui .dialog-ux .modal-ux-content label {
          color: var(--foreground);
          font-family: var(--font-sans);
        }

        .swagger-ui .dialog-ux .modal-ux-header .close-modal {
          color: var(--muted-foreground);
        }

        .swagger-ui .auth-container {
          border-bottom: 1px solid var(--border);
        }

        .swagger-ui .auth-container .errors {
          background: var(--destructive-soft);
          border: 1px solid var(--destructive-border);
          border-radius: var(--radius);
          color: var(--destructive-fg);
        }

        .swagger-ui .scopes h2,
        .swagger-ui .scopes h3 {
          color: var(--foreground);
          font-family: var(--font-sans);
        }

        .swagger-ui section.models {
          background: var(--card);
          border: 1px solid var(--border);
          border-radius: var(--card-radius);
        }

        .swagger-ui section.models.is-open h4,
        .swagger-ui section.models h4 {
          border-bottom: 1px solid var(--border);
          color: var(--foreground);
          font-family: var(--font-sans);
        }

        .swagger-ui .model-container {
          background: var(--muted);
          border-radius: var(--radius);
        }

        .swagger-ui .loading-container .loading::after {
          border-color: var(--primary) transparent transparent;
        }

        /* Only chrome is RTL; code and JSON samples stay LTR. */
        .swagger-ui pre,
        .swagger-ui code,
        .swagger-ui textarea,
        .swagger-ui .microlight,
        .swagger-ui .highlight-code,
        .swagger-ui .model-example,
        .swagger-ui .opblock-summary-path,
        .swagger-ui .opblock-summary-path__deprecated {
          direction: ltr;
          text-align: left;
          unicode-bidi: embed;
        }
        """;
}
