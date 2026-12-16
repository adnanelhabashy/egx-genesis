import * as React from "react"
import { cva, type VariantProps } from "class-variance-authority"
import { cn } from "../lib/utils"
import { Slot } from "radix-ui"

const badgeVariants = cva(
  "inline-flex w-fit shrink-0 items-center justify-center gap-1.5 overflow-hidden rounded-full border border-transparent px-2.5 py-0.5 text-xs font-medium whitespace-nowrap transition-[color,background-color,border-color,box-shadow] duration-150 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] aria-invalid:border-destructive aria-invalid:ring-destructive/20 dark:aria-invalid:ring-destructive/40 [&>svg]:pointer-events-none [&>svg]:size-3",
  {
    variants: {
      variant: {
        default: "bg-primary text-primary-foreground [a&]:hover:bg-primary/90",
        secondary:
          "border-border bg-secondary text-secondary-foreground [a&]:hover:bg-secondary/80",
        destructive:
          "border-[var(--destructive-border)] bg-[var(--destructive-soft)] text-[var(--destructive-fg)] focus-visible:ring-destructive/20 dark:focus-visible:ring-destructive/40",
        success:
          "border-[var(--success-border)] bg-[var(--success-soft)] text-[var(--success-fg)]",
        warning:
          "border-[var(--warning-border)] bg-[var(--warning-soft)] text-[var(--warning-fg)]",
        info:
          "border-[var(--info-border)] bg-[var(--info-soft)] text-[var(--info-fg)]",
        gold:
          "border-[var(--gold-border)] bg-[var(--gold-soft)] text-[var(--gold)]",
        outline:
          "border-[var(--control-border)] text-foreground [a&]:hover:bg-[var(--primary-soft)] [a&]:hover:text-primary",
        ghost: "[a&]:hover:bg-[var(--primary-soft)] [a&]:hover:text-primary",
        link: "text-primary underline-offset-4 [a&]:hover:underline",
      },
    },
    defaultVariants: {
      variant: "default",
    },
  }
)

function Badge({
  className,
  variant = "default",
  asChild = false,
  ...props
}: React.ComponentProps<"span"> &
  VariantProps<typeof badgeVariants> & { asChild?: boolean }) {
  const Comp = asChild ? Slot.Root : "span"

  return (
    <Comp
      data-slot="badge"
      data-variant={variant}
      className={cn(badgeVariants({ variant }), className)}
      {...props}
    />
  )
}

export { Badge, badgeVariants }
