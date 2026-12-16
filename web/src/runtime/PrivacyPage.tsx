// ADR-0027 / #76: the privacy notice the External login links, in both languages. Retention is
// the period EGX's records-retention policy sets (ADR-0023 leaves it to stakeholder sign-off).
import { ShieldCheckIcon } from 'lucide-react'
import type { Locale } from '../i18n/strings'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'

const text: Record<Locale, { title: string; intro: string; items: string[] }> = {
  ar: {
    title: 'إشعار الخصوصية',
    intro: 'نجمع البيانات التالية لتشغيل طلباتك وحماية الحساب:',
    items: [
      'بيانات الحساب: الاسم والبريد الإلكتروني وبيانات تسجيل الدخول.',
      'ملف تعريف ارتباط الجلسة: ملف واحد يبقى على هذا النطاق فقط ويُحذف عند تسجيل الخروج أو انتهاء مدة الخمول.',
      'سجل النشاط: عمليات الدخول والتغييرات على الطلبات، في سجل تدقيق غير قابل للتعديل.',
      'مدة الاحتفاظ: نحتفظ بهذه البيانات للمدة التي تحددها سياسة EGX للاحتفاظ بالسجلات.',
    ],
  },
  en: {
    title: 'Privacy notice',
    intro: 'We collect the following to run your requests and protect your account:',
    items: [
      'Account data: your name, email address and login data.',
      'Session cookie: one cookie scoped to this host only, removed at sign-out or when the session goes idle.',
      'Activity log: sign-ins and changes to requests, in a tamper-evident audit trail.',
      'Retention: we keep this data for the period EGX\u2019s records-retention policy sets.',
    ],
  },
}

export function PrivacyPage({ lang }: { lang: Locale }) {
  const content = text[lang]
  return (
    <Card className="mx-auto max-w-2xl">
      <CardHeader className="border-b border-border pb-4">
        <CardTitle className="flex items-center gap-2.5">
          <span className="flex size-9 items-center justify-center rounded-xl border border-[var(--primary-border)] bg-[var(--primary-soft)] text-primary">
            <ShieldCheckIcon className="size-5" aria-hidden="true" />
          </span>
          <h2 id="privacy-title" className="text-xl font-semibold tracking-tight">{content.title}</h2>
        </CardTitle>
      </CardHeader>
      <CardContent className="space-y-4 pt-5">
        <p className="text-sm text-muted-foreground">{content.intro}</p>
        <ul className="list-disc space-y-2.5 ps-6 text-sm leading-relaxed text-foreground">
          {content.items.map((item) => <li key={item}>{item}</li>)}
        </ul>
      </CardContent>
    </Card>
  )
}
