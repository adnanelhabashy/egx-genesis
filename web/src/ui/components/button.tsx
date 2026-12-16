import * as React from "react"
import { cva, type VariantProps } from "class-variance-authority"
import { cn } from "../lib/utils"
import { Slot } from "radix-ui"

const buttonVariants = cva(
  "inline-flex shrink-0 items-center justify-center gap-2 rounded-[var(--radius)] text-sm font-medium whitespace-nowrap cursor-pointer transition-[color,background-color,border-color,box-shadow,transform] duration-150 ease-out outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:pointer-events-none disabled:opacity-50 aria-invalid:border-destructive aria-invalid:ring-destructive/20 dark:aria-invalid:ring-destructive/40 motion-safe:active:scale-[0.985] [&_svg]:pointer-events-none [&_svg]:shrink-0 [&_svg:not([class*='size-'])]:size-4",
  {
    variants: {
      variant: {
        default:
          "border border-transparent bg-primary [background-image:var(--primary-gradient)] text-primary-foreground shadow-[var(--shadow-xs)] hover:[background-image:var(--primary-gradient-hover)] hover:shadow-[var(--shadow-button)] motion-safe:hover:-translate-y-px active:translate-y-0 active:shadow-none",
        destructive:
          "border border-transparent bg-destructive text-destructive-foreground shadow-[var(--shadow-xs)] hover:bg-destructive/90 focus-visible:ring-destructive/25 dark:focus-visible:ring-destructive/40",
        outline:
          "border border-[var(--control-border)] bg-card text-foreground shadow-[var(--shadow-xs)] hover:border-primary/50 hover:bg-[var(--primary-soft)] hover:text-primary dark:bg-card/80 dark:hover:bg-[var(--primary-soft)]",
        secondary:
          "border border-border bg-secondary text-secondary-foreground hover:bg-secondary/80",
        ghost:
          "text-foreground hover:bg-[var(--primary-soft)] hover:text-primary",
        link: "text-primary underline-offset-4 hover:underline",
      },
      size: {
        default: "h-10 max-md:min-h-11 px-4 py-2 has-[>svg]:px-3.5",
        xs: "h-7 gap-1 rounded-[var(--radius-md)] px-2.5 text-xs has-[>svg]:px-2 [&_svg:not([class*='size-'])]:size-3",
        sm: "h-9 max-md:min-h-10 gap-1.5 rounded-[var(--radius-md)] px-3 has-[>svg]:px-2.5",
        lg: "h-11 rounded-[var(--radius)] px-6 has-[>svg]:px-4",
        icon: "size-10 max-md:size-11",
        "icon-xs": "size-7 rounded-[var(--radius-md)] [&_svg:not([class*='size-'])]:size-3",
        "icon-sm": "size-9 max-md:size-10",
        "icon-lg": "size-11",
      },
    },
    defaultVariants: {
      variant: "default",
      size: "default",
    },
  }
)

function Button({
  className,
  variant = "default",
  size = "default",
  asChild = false,
  loading = false,
  disabled,
  children,
  ...props
}: React.ComponentProps<"button"> &
  VariantProps<typeof buttonVariants> & {
    asChild?: boolean
    loading?: boolean
  }) {
  const Comp = asChild ? Slot.Root : "button"

  return (
    <Comp
      data-slot="button"
      data-variant={variant}
      data-size={size}
      data-loading={loading ? "true" : undefined}
      disabled={disabled || loading}
      aria-busy={loading || undefined}
      className={cn(buttonVariants({ variant, size, className }))}
      {...props}
    >
      {children}
    </Comp>
  )
}

export { Button, buttonVariants }
