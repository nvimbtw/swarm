import { cn } from '../../lib/cn'

export const buttonStyles = {
  primary:
    'inline-flex h-9 items-center justify-center gap-2 rounded-control bg-primary px-3 text-sm font-medium text-primary-fg transition-colors duration-[var(--duration-fast)] hover:bg-primary-hover active:bg-primary-active disabled:pointer-events-none disabled:opacity-50 max-sm:min-h-11',
  quiet:
    'inline-flex h-9 items-center gap-2 rounded-control px-2 text-sm text-ink-muted transition-colors duration-[var(--duration-fast)] hover:bg-hover hover:text-primary active:bg-selected active:text-ink disabled:pointer-events-none disabled:opacity-50 max-sm:min-h-11',
  icon: 'inline-flex size-8 items-center justify-center rounded-control text-ink-muted transition-colors duration-[var(--duration-fast)] hover:bg-hover hover:text-ink active:bg-selected active:text-ink disabled:pointer-events-none disabled:opacity-50 max-sm:min-h-11 max-sm:min-w-11',
} as const

export type ButtonVariant = keyof typeof buttonStyles

export function buttonClass(variant: ButtonVariant, className?: string) {
  return cn(buttonStyles[variant], className)
}
