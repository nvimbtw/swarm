import { useContext, useEffect, useRef } from 'react'
import { connectionStatus } from '../../lib/connection-status'
import { DiagnosticsContext } from '../../lib/use-diagnostics'
import { matrixRain } from '../../vendor/ascii-magic'

// Low frame rate: this is ambient motion behind text, not a feature.
const FPS = 10
const PIECE_COLS = matrixRain.meta.cols
const PIECE_ROWS = matrixRain.meta.rows
// shortcut: JetBrains Mono at 10px is ~6px per glyph; measure it if the font size changes.
const GLYPH_W = 6
const LINE_H = 14
// Each tile runs this many seconds apart so neighbouring tiles never show the same drops.
const TILE_PHASE = 7.3

/** One frame of the rain with its dim backdrop code removed, tiled to cover `cols` × `rows` tiles. */
export function rainText(draw: ReturnType<typeof matrixRain.default>, seconds: number, cols = 1, rows = 1) {
  const tiles = Array.from({ length: cols * rows }, (_, i) => {
    const frame = draw(seconds + i * TILE_PHASE)
    if (typeof frame === 'string') return frame.split('\n')
    const colors = frame.color.split('\n')
    // Keys 0–2 are the piece's dim backdrop code; keep only the falling drops.
    return frame.text
      .split('\n')
      .map((line, y) => [...line].map((ch, x) => (colors[y][x] > '2' ? ch : ' ')).join(''))
  })
  const lines: string[] = []
  for (let ty = 0; ty < rows; ty++) {
    for (let y = 0; y < PIECE_ROWS; y++) {
      lines.push(Array.from({ length: cols }, (_, tx) => tiles[ty * cols + tx][y] ?? '').join(''))
    }
  }
  return lines.join('\n')
}

/**
 * Falling glyphs behind a section. They fall at full speed while the server is live,
 * and slowly when it is not. Only as many tiles as the area needs are drawn.
 */
export function SectionTexture({ tone = 'ink' }: { tone?: 'ink' | 'warm' }) {
  const ref = useRef<HTMLPreElement>(null)
  const elapsed = useRef<number | null>(null)
  const diagnostics = useContext(DiagnosticsContext)
  const live = diagnostics ? connectionStatus(diagnostics).tone === 'live' : false
  const color = tone === 'warm' ? 'var(--texture-warm)' : 'var(--texture-ink)'
  const opacity = tone === 'warm' ? 'var(--texture-warm-opacity)' : 'var(--texture-opacity)'

  useEffect(() => {
    const pre = ref.current
    if (!pre) return
    const draw = matrixRain.default()
    // A random start keeps several textures on one page from falling in lockstep.
    elapsed.current ??= Math.random() * 100
    const paint = () => {
      const cols = Math.max(1, Math.ceil(pre.clientWidth / (PIECE_COLS * GLYPH_W)))
      const rows = Math.max(1, Math.ceil(pre.clientHeight / (PIECE_ROWS * LINE_H)))
      pre.textContent = rainText(draw, elapsed.current ?? 0, cols, rows)
    }
    paint()
    if (window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) return

    let last = performance.now()
    const speed = live ? 1 : 0.25
    const timer = window.setInterval(() => {
      const now = performance.now()
      const step = now - last
      last = now
      if (document.hidden) return
      elapsed.current = (elapsed.current ?? 0) + (step / 1000) * speed
      paint()
    }, 1000 / FPS)
    return () => window.clearInterval(timer)
  }, [live])

  return (
    <div
      className="pointer-events-none absolute inset-0 overflow-hidden"
      style={{ color, opacity }}
      aria-hidden="true"
    >
      <pre
        ref={ref}
        className="absolute inset-0 m-0 overflow-hidden font-mono text-[10px] leading-[14px] select-none"
      />
    </div>
  )
}
