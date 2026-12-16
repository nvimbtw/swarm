import type { ComponentType, SVGProps } from 'react'
import { AdminIcon, OverviewIcon, WorkIcon } from '../ui/icons'

export interface NavItem {
  to: string
  label: string
  icon: ComponentType<SVGProps<SVGSVGElement>>
}

export const NAV_ITEMS: NavItem[] = [
  { to: '/overview', label: 'Overview', icon: OverviewIcon },
  { to: '/work', label: 'Work', icon: WorkIcon },
  { to: '/admin', label: 'Admin', icon: AdminIcon },
]
