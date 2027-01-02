// Form.io ships its messages in English only. These are the ones a reader of an Arabic Form can
// meet while filling it in; a message that is missing here stays in English (#530).
const ar: Record<string, string> = {
  error: 'يرجى تصحيح الأخطاء التالية قبل الإرسال.',
  submitError: 'يرجى مراجعة النموذج وتصحيح جميع الأخطاء قبل الإرسال.',
  errorsListNavigationMessage: 'انقر للانتقال إلى الحقل الذي فيه الخطأ.',
  complete: 'تم الإرسال',
  required: 'الحقل «{{field}}» مطلوب.',
  requiredDayField: 'الحقل «{{ field }}» مطلوب.',
  requiredDayEmpty: 'الحقل «{{ field }}» مطلوب.',
  requiredMonthField: 'الحقل «{{ field }}» مطلوب.',
  requiredYearField: 'الحقل «{{ field }}» مطلوب.',
  array_nonempty: 'الحقل «{{field}}» مطلوب.',
  pattern: 'قيمة الحقل «{{field}}» لا تطابق النمط {{pattern}}.',
  minLength: 'الحد الأدنى لعدد أحرف «{{field}}» هو {{length}}.',
  maxLength: 'الحد الأقصى لعدد أحرف «{{field}}» هو {{length}}.',
  minWords: 'الحد الأدنى لعدد كلمات «{{field}}» هو {{length}}.',
  maxWords: 'الحد الأقصى لعدد كلمات «{{field}}» هو {{length}}.',
  min: 'يجب ألا تقل قيمة «{{field}}» عن {{min}}.',
  max: 'يجب ألا تزيد قيمة «{{field}}» على {{max}}.',
  minSelectedCount: 'الحد الأدنى لعدد الاختيارات هو {{minCount}}.',
  maxSelectedCount: 'الحد الأقصى لعدد الاختيارات هو {{maxCount}}.',
  select: 'الاختيار في «{{field}}» غير صالح.',
  invalidOption: 'قيمة الحقل «{{field}}» غير صالحة.',
  valueIsNotAvailable: 'قيمة الحقل «{{ field }}» غير صالحة.',
  invalid_email: 'يجب أن يكون «{{field}}» بريدًا إلكترونيًا صالحًا.',
  invalid_date: 'قيمة «{{field}}» ليست تاريخًا صالحًا.',
  invalid_day: 'قيمة «{{field}}» ليست يومًا صالحًا.',
  invalidDay: 'قيمة «{{field}}» ليست يومًا صالحًا.',
}

/** The `i18n` option of a Form.io form. */
export const formioTexts = { ar }
