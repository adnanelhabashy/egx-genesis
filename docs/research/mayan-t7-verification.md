# T7 Mayan Arabic/English and Genesis look — verification

Evidence for the T7 overlay (ADR-0059). Local isolated Compose project `egx-t7-check`
(repository `compose.yml` + a local override for a dedicated Keycloak on loopback port
18080 and an isolated project prefix); raw screenshots and logs stayed outside the repository
in `C:/Projects/egx-t7-check/shots` and `C:/Projects/egx-t7-check/trans`. Nothing was pushed.

## Overlay (no Mayan source fork)

`docker/mayan/overlay/` is a small Django app `egx_mayan_overlay` mounted read-only and copied
to `/opt/egx-overlay` at container start (`docker/mayan/entrypoint.sh`), loaded with
`MAYAN_COMMON_EXTRA_APPS_PRE=[egx_mayan_overlay]` and `PYTHONPATH=/opt/egx-overlay`. It holds
only:

- `templates/`: `appearance/root.html`, `appearance/base_plain.html` (add the local stylesheet
  and Genesis favicon), `authentication/login.html` (Genesis login layout),
  `appearance/menus/topbar.html` (Genesis mark), and an empty
  `fundraisers/app/login_content.html`. Mayan 4.12.2's `fundraisers` app renders a promotional
  Knowledge Base card on the login page that pulls remote images from forum.mayan-edms.com; the
  overlay removes that card because it is not an EGX feature and would make an external request.
- `static/egx_overlay/css/genesis.css` + bundled SVG marks copied from the Genesis Keycloak
  theme (`genesis-mark.svg`, `genesis-wordmark.svg`, `genesis-pattern.svg`). No CDN, no remote
  font: the Genesis system font stack (`system-ui`, Segoe UI, Noto Naskh/Sans Arabic, Tahoma)
  is used; all assets are local.
- `locale/ar/LC_MESSAGES/django.po` compiled to `.mo` at container boot by
  `docker/mayan/overlay/compile_mo.py` (Mayan's image has no `msgfmt` binary). `has_static_media
  = True` on the AppConfig makes Mayan's finder collect the overlay static into WhiteNoise.

Compose behaviour: the `mayan` and `mayan-setup` services mount the overlay; `mayan-setup`
removes Mayan's `AutoAdminSingleton` row so the install banner no longer displays the bootstrap
admin password in plaintext (and the plaintext password is not kept in that table). Password
reset is disabled (`MAYAN_AUTHENTICATION_DISABLE_PASSWORD_RESET=True`) because Keycloak OIDC is
the login.

## Genesis look

- Login page: two-pane Genesis layout (deep teal gradient + pattern/mark panel, Genesis
  wordmark on the card, single "Login via OIDC" action), LTR and RTL.
- Global: Genesis palette mapped onto Bootstrap 5 tokens (primary `#0f766e`, hover `#115e59`,
  light canvas `#f8fafc` / `#0f172a`, dark canvas `#0b1220` / `#111a2b` / `#2dd4bf`, cards,
  borders, focus ring, tables, pagination, sidebar, topbar gradient + Genesis mark).
- Contrast: `node docker/mayan/overlay/check_contrast.mjs` passes all 21 palette pairs
  (text >= 4.5:1, control borders >= 3:1; e.g. light body 17.06:1, light link 5.23:1, light
  primary button 5.47:1, brand text on panel end 5.23:1, dark body 17.89:1, dark primary
  button 10.06:1, dark control border 6.79:1).

## Arabic coverage

Scanner (`scan_missing.py`, run inside the pinned image) collected static gettext strings from
each app's Python (`_`, `gettext`, `gettext_lazy`, `gettext_noop`), Django templates
(`{% trans %}`, `{% blocktrans %}`) and JavaScript (`gettext(...)`, `interpolate(...)`),
excluding tests/migrations, and compared them with the image's compiled `ar` and `ar_EG`
catalogs union. **648 strings across 60 apps were missing before; the overlay catalog provides
a translation for every one (after: 0 missing per app).** Each translation was checked to keep
every `%s`/`%(name)s`/`{{ var }}`/`{% tag %}` placeholder and markup token.

| App | Missing before | Missing after |
| --- | ---: | ---: |
| sequences | 75 | 0 |
| appearance_bootstrap | 47 | 0 |
| documents | 47 | 0 |
| task_manager | 44 | 0 |
| converter | 35 | 0 |
| authentication_attempts | 32 | 0 |
| authentication | 29 | 0 |
| dependencies | 28 | 0 |
| appearance | 24 | 0 |
| smart_settings | 22 | 0 |
| dynamic_search | 18 | 0 |
| file_metadata_openai | 17 | 0 |
| document_states | 15 | 0 |
| mailer | 14 | 0 |
| duplicates | 13 | 0 |
| rest_api | 12 | 0 |
| server_side_events | 12 | 0 |
| service_workers | 12 | 0 |
| common | 10 | 0 |
| databases | 10 | 0 |
| file_caching | 9 | 0 |
| source_compressed | 9 | 0 |
| document_indexing | 8 | 0 |
| storage | 7 | 0 |
| templating | 7 | 0 |
| app_manager | 6 | 0 |
| autoadmin | 6 | 0 |
| dashboards | 6 | 0 |
| sources | 6 | 0 |
| django_gpg | 5 | 0 |
| document_favorites | 5 | 0 |
| document_parsing | 5 | 0 |
| document_signatures | 5 | 0 |
| file_metadata | 4 | 0 |
| ocr | 4 | 0 |
| platforms | 4 | 0 |
| file_metadata_clamav | 3 | 0 |
| organizations | 3 | 0 |
| document_comments | 2 | 0 |
| forms | 2 | 0 |
| linking | 2 | 0 |
| mayan_statistics | 2 | 0 |
| mime_types | 2 | 0 |
| permissions | 2 | 0 |
| signature_captures | 2 | 0 |
| user_management | 2 | 0 |
| views | 2 | 0 |
| acls | 1 | 0 |
| backends | 1 | 0 |
| credentials_google | 1 | 0 |
| events | 1 | 0 |
| logging | 1 | 0 |
| messaging | 1 | 0 |
| metadata | 1 | 0 |
| platforms_sentry | 1 | 0 |
| quotas | 1 | 0 |
| source_sane_scanners | 1 | 0 |
| source_web_forms | 1 | 0 |
| web_links | 1 | 0 |
| **Total** | **648** | **0** |

Ten entries are deliberately left in Latin script because they are product/technical names,
not translatable UI wording: Flatly (theme name), API, LibreOffice, Django ORM, Elasticsearch,
Whoosh, File::MimeInfo, Tesseract, Redis, SANE scanimage. Two overlay-only strings added by the
new login template are also translated (`Document management`, `Egyptian Exchange`).

### Rendered pages: anything still in English (Arabic session)

A browser pass over the main Arabic screens collected the visible Latin tokens
(`shots/ar-leftover-latin.json`). What remains is not missing gettext catalog entries:

- Product/copyright identity: `Mayan EDMS` (28), `Roberto Rosario` (14), plus the bundled
  Mayan licence/about links. Mayan's product name is kept as the product identity.
- Technical acronyms/themes: `OCR`, `PDF`, `ACL`, `EGX`, `OIDC`, `PARTIAL` (search-match marker).
- Third-party bundled viewer/JS strings outside Django gettext: `Page 1 of 1` (document page
  viewer), `Shift` (selection hint in the bundled table/JS code). Mayan has no catalog key for
  them; translating them would need a Mayan source change or a second JS patch, which the
  overlay-only rule forbids. Listed as the measured limit.
- Seeded demo content (not UI): document labels `Arabic scan` / `English scan` / `Arabic text
  PDF` / `English text PDF`, file names `scan-ara.pdf`, metadata/tag values
  `Finance / المالية`, `Operations / العمليات`, `Reference / المرجع`, `Department / الإدارة`,
  `مراجعة / Review`, and record ids `EGX-2026-001..004`. These were deliberately mixed-language
  values to check that Mayan stores and shows both scripts.

The rendered Arabic titles confirm overlay + image catalogs applied, e.g. `جميع الوثائق`,
`تحميل الوثيقة`, `البيانات الوصفية للوثيقة`, `سياسات الاحتفاظ لنوع الوثيقة`, `نتائج البحث عن:
البوصلة في الوثيقة`, `سير عمل الوثيقة`, and localized OCR timestamp
`ديسمبر 31, 2026, 7:18 م` in Africa/Cairo.

## Live Keycloak OIDC login and screenshots

Login flow proved in headless Chromium against the real pinned Mayan image and the repository
Keycloak realm (Keycloak 26.8 on an isolated port): Mayan `/authentication/login/` → "Login via
OIDC" → Keycloak `realm=egx-genesis` with the Genesis login theme → `sara.adel` →
`/oidc/callback/` → Mayan `#/home/`. 16 screens captured in English LTR and 16 in Arabic RTL
(`en-*.png`, `ar-*.png`, metadata in `shots/screens.jsonl`): login, Keycloak login, home,
documents, upload wizard, preview, versions, document types/retention policies, metadata, tags,
GPG signatures, signature captures, OCR, document workflows, setup items, search results.

- Browser network log: **0 external requests** in both languages across all captured screens
  (`en-external.json`, `ar-external.json` are empty), and 0 page errors.
- Search screens: English `sextant` returns `EGX-2026-004`; Arabic `البوصلة` returns
  `EGX-2026-002` (after the documented `search_reindex` repair for the known burst index miss).
- Mailer: Mayan's SMTP settings point at the internal relay (Mailpit in dev); a Django mail
  send with Arabic subject delivered to Mailpit (`total=1`, subject preserved, from
  `mayan@egx.local` to `approver@egx.local`). The Mailer UI profile send itself was not
  exercised (uses the same SMTP configuration); noted as a limit.

## T14 credential-exposure fix

The T14 review found that Mayan's upstream `appearance_app_templates login_content` hook on the
login page could render the `autoadmin` bootstrap-credential partial before `mayan-setup`
removed the `AutoAdminSingleton` row. The overlay now:

- `templates/authentication/login.html` no longer calls
  `appearance_app_templates template_name='login_content'`;
- `templates/autoadmin/app/login_content.html` and `templates/autoadmin/credentials.html` are
  empty overlay templates (comment only), shadowing the upstream partial that reads the stored
  plaintext password.

With the overlay mounted, the login page cannot render the stored admin password at any point
in first boot; `mayan-setup`'s removal of the `AutoAdminSingleton` row remains defense in
depth. Verified by template inspection in this pass (no live pre-setup render was repeated).

## Limits

- Third-party JS strings (`Page 1 of 1`, `Shift`) and Mayan product/copyright text remain in
  English; changing them needs a fork or JS patch, which the overlay rule excludes.
- Keycloak login screenshots use an isolated Keycloak imported from the dev realm JSON; T7
  verifies the client and redirect, production realm values come from `deploy/.env`.
- The Arabic catalog is machine-assisted and spot-checked; legal/product-term review by an
  Arabic-speaking EGX reviewer remains recommended before release.
- Mayan's `fundraisers` promotional card is suppressed (external links/images); the app stays
  installed and the feature list records it as an offline/external limit.
