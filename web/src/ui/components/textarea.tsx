import * as React from "react"
import { cn } from "../lib/utils"

function Textarea({ className, ...props }: React.ComponentProps<"textarea">) {
  return (
    <textarea
      data-slot="textarea"
      className={cn(
        "flex field-sizing-content min-h-20 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3.5 py-2.5 text-base text-foreground shadow-[var(--shadow-xs)] transition-[border-color,box-shadow,background-color] duration-150 ease-out outline-none placeholder:text-muted-foreground/80 hover:border-[var(--input-hover)] focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:cursor-not-allowed disabled:opacity-50 aria-invalid:border-destructive aria-invalid:ring-destructive/20 md:text-sm dark:aria-invalid:ring-destructive/40",
        className
      )}
      {...props}
    />
  )
}

export { Textarea }
