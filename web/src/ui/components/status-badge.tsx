import type { ReactNode } from 'react'
import {
  AlertTriangleIcon,
  CheckCircle2Icon,
  ClockIcon,
  FileEditIcon,
  HandIcon,
  SparklesIcon,
  XCircleIcon,
} from 'lucide-react'
import { Badge } from './badge'
import { cn } from '../lib/utils'

export type SemanticStatusKind =
  | 'success'
  | 'warning'
  | 'info'
  | 'destructive'
  | 'gold'
  | 'neutral'

const TONE_ICON: Record<SemanticStatusKind, ReactNode> = {
  success: <CheckCircle2Icon className="size-3 shrink-0" aria-hidden="true" />,
  warning: <AlertTriangleIcon className="size-3 shrink-0" aria-hidden="true" />,
  info: <ClockIcon className="size-3 shrink-0" aria-hidden="true" />,
  destructive: <XCircleIcon className="size-3 shrink-0" aria-hidden="true" />,
  gold: <SparklesIcon className="size-3 shrink-0" aria-hidden="true" />,
  neutral: <FileEditIcon className="size-3 shrink-0" aria-hidden="true" />,
}

const TONE_TO_VARIANT: Record<
  SemanticStatusKind,
  'success' | 'warning' | 'info' | 'destructive' | 'gold' | 'secondary'
> = {
  success: 'success',
  warning: 'warning',
  info: 'info',
  destructive: 'destructive',
  gold: 'gold',
  neutral: 'secondary',
}

export function StatusBadge({
  tone = 'neutral',
  icon,
  children,
  className,
}: {
  tone?: SemanticStatusKind
  icon?: ReactNode
  children: ReactNode
  className?: string
}) {
  return (
    <Badge
      variant={TONE_TO_VARIANT[tone]}
      className={cn('gap-1.5 font-medium', className)}
    >
      {icon ?? TONE_ICON[tone]}
      <span>{children}</span>
    </Badge>
  )
}

export function taskStateTone(state: string): { tone: SemanticStatusKind; icon?: ReactNode } {
  switch (state) {
    case 'Completed':
      return { tone: 'success' }
    case 'Claimed':
      return { tone: 'info', icon: <HandIcon className="size-3 shrink-0" aria-hidden="true" /> }
    case 'Escalated':
      return { tone: 'destructive' }
    case 'Queued':
    case 'Pending':
      return { tone: 'gold', icon: <ClockIcon className="size-3 shrink-0" aria-hidden="true" /> }
    default:
      return { tone: 'neutral' }
  }
}
