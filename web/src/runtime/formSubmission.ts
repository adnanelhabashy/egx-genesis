export interface FormTarget { key: string; recordEntity: string }

/** What submitting a Form may do for this reader (#542), from GET /api/runtime/forms/{key}. */
export interface FormSubmission {
  entryPoints: FormTarget[]
  /** The Form has Entry Points, and the reader may start none of them. */
  startDenied: boolean
}

/** Undefined when the answer does not say, so the caller never falls back to saving a record. */
export function readFormSubmission(body: unknown): FormSubmission | undefined {
  if (typeof body !== 'object' || body === null || !('submission' in body)) return undefined
  const value = body.submission as Partial<FormSubmission> | null
  return Array.isArray(value?.entryPoints) && typeof value.startDenied === 'boolean'
    ? { entryPoints: value.entryPoints, startDenied: value.startDenied }
    : undefined
}
