import { Link } from 'react-router-dom'
import { buttonClass } from '../components/ui/button'
import { PageHeader } from '../components/ui/PageHeader'
import { usePageMeta } from '../lib/document-meta'

export function PreviewNotice({ title }: { title: string }) {
  usePageMeta({
    title: `${title} · Swarm`,
    description: `${title} is not built yet.`,
    path: `/${title.toLowerCase()}`,
  })

  return (
    <>
      <PageHeader title={title} />
      <div className="max-w-[62ch] pt-2">
        <p className="font-display text-xl text-ink">Not built yet</p>
        <p className="mt-3 text-sm leading-relaxed text-ink-secondary">
          Admin has the queue, sessions, and work board with demo data. Overview shows live
          connections from the server.
        </p>
        <Link to="/admin" className={buttonClass('primary', 'mt-6')}>
          Go to Admin
        </Link>
      </div>
    </>
  )
}

export function NotFoundPage() {
  usePageMeta({
    title: 'Page not found · Swarm',
    description: 'That page does not exist on the Swarm dashboard.',
    path: '/404',
  })

  return (
    <>
      <PageHeader title="Page not found" />
      <div className="max-w-[62ch] pt-2">
        <p className="text-sm leading-relaxed text-ink-secondary">
          The address does not match a page on this dashboard.
        </p>
        <Link to="/admin" className={buttonClass('primary', 'mt-6')}>
          Go to Admin
        </Link>
      </div>
    </>
  )
}
