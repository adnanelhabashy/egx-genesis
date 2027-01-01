import { useLocale } from '../i18n/LocaleProvider'
import { Button } from '../ui/components/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../ui/components/dialog'

/** Asks before unsaved edits are dropped; closing the dialog any other way means staying. */
export function UnsavedChangesDialog({ open, onStay, onLeave }: {
  open: boolean
  onStay: () => void
  onLeave: () => void
}) {
  const { t, dir, locale } = useLocale()
  return (
    <Dialog open={open} onOpenChange={(next) => { if (!next) onStay() }}>
      <DialogContent dir={dir} lang={locale}>
        <DialogHeader>
          <DialogTitle>{t('studio.unsavedChangesTitle')}</DialogTitle>
          <DialogDescription>{t('studio.unsavedChangesBody')}</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" onClick={onStay}>{t('studio.stay')}</Button>
          <Button type="button" variant="destructive" onClick={onLeave}>{t('studio.leave')}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

