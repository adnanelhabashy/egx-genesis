import type { RefObject } from 'react'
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

export type DraftActionMode = 'delete' | 'discard'

export interface DeleteDraftDialogProps {
  open: boolean
  mode: DraftActionMode
  definitionLabel?: string
  busy?: boolean
  triggerRef?: RefObject<HTMLElement | null>
  onOpenChange: (open: boolean) => void
  onConfirm: () => void
}

/** Confirmation dialog for deleting an unpublished Draft or discarding Draft edits back to the active Version. */
export function DeleteDraftDialog({
  open,
  mode,
  definitionLabel,
  busy = false,
  triggerRef,
  onOpenChange,
  onConfirm,
}: DeleteDraftDialogProps) {
  const { t, dir, locale } = useLocale()
  const isDelete = mode === 'delete'
  const body = t(isDelete ? 'studio.deleteDraftBody' : 'studio.discardBody')

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (!busy) onOpenChange(next)
      }}
    >
      <DialogContent
        dir={dir}
        lang={locale}
        onCloseAutoFocus={(event) => {
          const trigger = triggerRef?.current
          if (trigger && trigger.isConnected) {
            event.preventDefault()
            trigger.focus()
          }
        }}
      >
        <DialogHeader>
          <DialogTitle>{t(isDelete ? 'studio.deleteDraftTitle' : 'studio.discardTitle')}</DialogTitle>
          <DialogDescription>
            {definitionLabel ? `${definitionLabel} — ${body}` : body}
          </DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" disabled={busy} onClick={() => onOpenChange(false)}>
            {t('studio.cancel')}
          </Button>
          <Button
            type="button"
            variant={isDelete ? 'destructive' : 'default'}
            loading={busy}
            disabled={busy}
            onClick={onConfirm}
          >
            {t(isDelete ? 'studio.delete' : 'studio.discardConfirm')}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}
