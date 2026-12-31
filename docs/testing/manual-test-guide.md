# Manual test guide — Mayan document store and e-signature (draft for T12)

Simple steps a tester can follow by hand. Each step says what should happen and what is built today. Tags: **[T6]**, **[T7]** built; **[T8]**, **[T9]**, **[T11]** not built yet.

## 1. Start the stack

1. Run `docker compose up -d`. Wait for all services to be healthy. **[T6/T7]**

## 2. Upload and scan — العربية below each step

2. Sign in to Genesis and open a Form with an Attachment field. Upload a clean PDF. **[T6]**
   Expected: upload finishes and the file can be downloaded after a short wait.
   بالعربية: سجّل الدخول، افتح نموذجاً فيه حقل مرفقات، ارفع ملف PDF سليماً. يجب أن يكتمل الرفع ويصبح الملف قابلاً للتنزيل بعد لحظات.
3. In Mayan (service identity view), the same PDF appears with the same content. **[T6]**
   Expected: byte-identical file, searchable in Mayan's index.
   بالعربية: يظهر الملف نفسه في Mayan بنفس المحتوى وقابل للبحث.
4. Upload an EICAR test file renamed to `file.pdf`. **[T6]**
   Expected: rejected (415) or quarantined forever; it never appears in Mayan.
   بالعربية: ارفع ملف اختبار خبيث متنكراً في اسم PDF. المتوقع: يرفض أو يبقى محجوباً، ولا يظهر في Mayan أبداً.
5. Upload a `.exe` or a macro DOCX renamed to `.pdf`. **[T6]**
   Expected: rejected by type check; never reaches Mayan.
   بالعربية: ارفع ملفاً من نوع خاطئ متنكراً في صيغة PDF. المتوقع: يرفض ولا يصل إلى Mayan.

## 3. Permissions

6. As a user with no rights on the Record, try: file download, preview, search for its text. **[T6]**
   Expected: all refused (403/404); the same user's Mayan login also sees nothing (no ACL grant).
   بالعربية: كمستخدم بلا صلاحية على السجل، جرّب التنزيل والمعاينة والبحث عن نصه. المتوقع: يرفض كلها، ولا يراه في Mayan أيضاً.
7. As a user with Record rights but a hidden field, repeat. **[T6]**
   Expected: still nothing through that field.
   بالعربية: كمستخدم له حق على السجل لكن الحقل مخفي عنه، كرّر المحاولة. المتوقع: لا شيء.

## 4. Arabic OCR and search

8. Upload an Arabic scanned PDF. Search for a word from it in Arabic. **[T6]**
   Expected: found. If it misses, record the fixture and the words tried (measured limit per T3's working configurations: `tessdata_best` Arabic model, PNG rendering).
   بالعربية: ارفع ملف PDF ممسوحاً بالعربية وابحث عن كلمة منه. المتوقع: يعثر عليها.

## 5. Look and language

9. Open Mayan login and the document list in Arabic and in English. **[T7]**
   Expected: Genesis logo, colours and fonts; the layout flips to RTL in Arabic and LTR in English; login shows the Genesis look.
   بالعربية: افتح صفحة الدخول وقائمة المستندات بالعربية وبالإنجليزية. المتوقع: شكل Genesis نفسه، واتجاه RTL بالعربية وLTR بالإنجليزية.

## 6. Signature step

10. As a Creator, add a Signature Step to a Workflow and publish. **[T8 — not built yet]**
11. As the approver, open the task and sign by drawing with a finger/mouse; then repeat with your saved signature image. **[T8 — not built yet]**
12. Open the Signed Copy. **[T8 — not built yet]**
    Expected: new file; the original is unchanged; Arabic names/dates on the signature area are readable; the Signature Record (signer, time, method, SHA-256 pair) is in the audit.
    بالعربية: افتح النسخة الموقعة. المتوقع: ملف جديد والأصل كما هو، والنص العربي فيه واضح، وسجل التوقيع موجود في التدقيق.
13. Try the step on a DOCX attachment. **[T8 — not built yet]**
    Expected: clear refusal message; nothing signed or converted.
    بالعربية: جرّب التوقيع على مرفق DOCX. المتوقع: رسالة رفض واضحة دون تحويل أو توقيع.

## 7. Email approval

14. Configure a step for email approval and trigger it. **[T9 — not built yet]**
15. Open Mailpit and find the email. **[T9 — not built yet]**
    Expected: one "Review and sign" button, no document, no record data; the page asks for the approver's authenticator code before showing anything.
    بالعربية: افتح البريد وابحث عن الرسالة. المتوقع: زر مراجعة وتوقيع واحد فقط، بلا مستند ولا بيانات، وتطلب الصفحة رمز التحقق قبل العرض.
16. Approve with a drawn signature; check the receipt page and the audit row. **[T9 — not built yet]**
17. Negative tests, each expected to refuse with an audit row: use the same link twice; open an expired link; forge a token; forward the link to another user. **[T9 — not built yet]**
    بالعربية: اختبارات الرفض: الرابط مرتين، رابط منتهٍ، رمز مزوّر، تحويل الرابط لمستخدم آخر — يجب أن يرفضها جميعاً ويسجلها.
18. Reject with a comment; check the comment appears on the task. **[T9 — not built yet]**

## 8. Email designer

19. As an Admin, open the email designer, build an Arabic and an English layout, preview both, and send a test send. **[T11 — not built yet]**
    Expected: the test email arrives to your own address only; the approval button is visible text (not an image) in both languages.
    بالعربية: كمسؤول، افتح مصمم البريد وابنِ تخطيطاً بالعربية وآخر بالإنجليزية وعاينهما وأرسل بريد تجربة. المتوقع: يصل البريد لعنوانك أنت فقط، وزر الموافقة نص ظاهر في اللغتين.
20. Try to break the rules: paste HTML into a text block, delete the button block, add a second button, use a low-contrast colour, upload a 5 MB image. **[T11 — not built yet]**
    Expected: each is refused with a clear message naming the block.
    بالعربية: حاول كسر القواعد: لصق HTML، حذف زر الموافقة، زر ثانٍ، لون ضعيف التباين، صورة 5 ميغا — يرفضها كلها برسالة واضحة.

## 9. Full suite

21. Run `scripts/test.sh` and report the pass/fail/skip counts. **[T12]**
    بالعربية: شغّل حزمة الاختبارات وسجّل الأعداد.
