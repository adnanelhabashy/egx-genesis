import { cn } from './lib/utils'

/** Exact Genesis monogram SVG shared with Keycloak login and the Razor profile page. */
export function GenesisMark({ className }: { className?: string }) {
  return (
    <svg
      viewBox="0 0 40 40"
      fill="none"
      aria-hidden="true"
      focusable="false"
      className={cn('size-8 shrink-0 text-primary', className)}
    >
      <path
        fill="currentColor"
        fillRule="evenodd"
        d="M11 2H29A9 9 0 0 1 38 11V29A9 9 0 0 1 29 38H11A9 9 0 0 1 2 29V11A9 9 0 0 1 11 2ZM26.5 14.5A8.5 8.5 0 1 0 28 23.25V18.5H19.5V21.75H24.4A5.25 5.25 0 1 1 23.05 16.6L26.5 14.5Z"
      />
    </svg>
  )
}

/** Subtle architectural pattern mirroring login/profile; rendered fixed behind main chrome. */
export function GenesisPatternBackdrop() {
  return (
    <svg
      aria-hidden="true"
      focusable="false"
      viewBox="0 0 640 800"
      preserveAspectRatio="xMidYMid slice"
      fill="none"
      className="pointer-events-none fixed inset-0 z-0 size-full opacity-75"
    >
      <g stroke="var(--pattern-stroke)" strokeWidth="1">
        <circle cx="96" cy="680" r="180" />
        <circle cx="96" cy="680" r="270" />
        <circle cx="96" cy="680" r="360" />
        <circle cx="96" cy="680" r="450" />
        <circle cx="560" cy="110" r="140" />
        <circle cx="560" cy="110" r="220" />
      </g>
      <g stroke="var(--pattern-accent)" strokeWidth="1">
        <path d="M-40 610 Q 180 510 380 550 T 700 430" />
        <path d="M-40 660 Q 190 560 390 600 T 700 480" />
        <path d="M-40 710 Q 200 610 400 650 T 700 530" />
      </g>
    </svg>
  )
}
