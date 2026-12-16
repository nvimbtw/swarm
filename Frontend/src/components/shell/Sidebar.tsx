import { Link } from 'react-router-dom'
import { ConnectionCount } from './ConnectionCount'
import { SectionTexture } from './SectionTexture'
import { NavList } from './NavList'
import { ThemeToggle } from './ThemeToggle'

interface SidebarProps {
  theme: 'dark' | 'light'
  onToggleTheme: () => void
}

export function Sidebar({ theme, onToggleTheme }: SidebarProps) {
  return (
    <aside className="fixed inset-y-0 left-0 z-30 hidden w-60 flex-col border-r border-line bg-surface lg:flex">
      <div className="relative overflow-hidden px-5 py-5">
        <SectionTexture />
        <Link to="/" className="relative rounded-control font-display text-xl font-medium text-ink">
          Swarm
        </Link>
      </div>

      <nav aria-label="Primary" className="flex flex-col gap-0.5 px-3 py-3">
        <NavList />
      </nav>

      <div className="mt-auto border-t border-line px-4 py-4">
        <div className="flex items-start justify-between gap-3">
          <ConnectionCount />
          <ThemeToggle theme={theme} onToggle={onToggleTheme} className="shrink-0" />
        </div>

        <nav aria-label="Legal" className="mt-4 flex flex-wrap gap-x-3 gap-y-1 text-2xs">
          <Link to="/privacy" className="text-ink-muted hover:text-ink">
            Privacy
          </Link>
          <Link to="/imprint" className="text-ink-muted hover:text-ink">
            Imprint
          </Link>
          <Link to="/accessibility" className="text-ink-muted hover:text-ink">
            Accessibility
          </Link>
        </nav>
      </div>
    </aside>
  )
}
