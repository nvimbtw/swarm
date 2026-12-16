import { Link } from 'react-router-dom'
import { ConnectionCount } from './ConnectionCount'
import { NavList } from './NavList'
import { ThemeToggle } from './ThemeToggle'

interface MobileBarProps {
  theme: 'dark' | 'light'
  onToggleTheme: () => void
}

export function MobileBar({ theme, onToggleTheme }: MobileBarProps) {
  return (
    <header className="sticky top-0 z-30 border-b border-line bg-surface lg:hidden">
      <div className="flex items-center justify-between gap-3 px-4">
        <Link
          to="/"
          className="inline-flex min-h-11 items-center rounded-control font-display text-lg font-medium text-ink"
        >
          Swarm
        </Link>
        <div className="flex items-center gap-1">
          <ConnectionCount variant="bar" />
          <ThemeToggle theme={theme} onToggle={onToggleTheme} className="min-h-11 min-w-11" />
        </div>
      </div>
      <nav
        aria-label="Primary"
        className="flex gap-1 overflow-x-auto px-4 sm:gap-4 [scrollbar-width:none]"
      >
        <NavList variant="bar" />
      </nav>
    </header>
  )
}
