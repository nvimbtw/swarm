import { useEffect, useRef, useState } from 'react'
import type { CompanionPose } from '../../data/fixtures'
import { cn } from '../../lib/cn'
import { COMPANION_ART } from './companion-frames'

// Frame sets by pixels per side, smallest first (see scripts/companion-ascii.py).
const SETS = [32, 64, 128] as const
// The ascii-magic kit's colour keys: each frame character indexes the pose's palette.
const KEYS = '0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ'
// Each pose is an 8-frame loop: about a second when busy, four seconds asleep.
const FPS: Record<CompanionPose, number> = {
  generating: 8,
  'request-sent': 6,
  'request-received': 6,
  away: 4,
  completed: 6,
  offline: 2,
}
// The pipe poses hold and rush instead of ticking evenly, in ms per frame (frames are listed
// in scripts/companion-ascii.py). Sending: hold the roll up, a quick suck into the mouth, the
// roll speeds up the pipe, then an empty pause. Receiving: the roll speeds up as it falls,
// lands, the claw dips with the catch, then holds it.
const FRAME_MS: Partial<Record<CompanionPose, number[]>> = {
  'request-sent': [700, 160, 90, 70, 55, 55, 300, 500],
  'request-received': [130, 90, 70, 60, 110, 140, 260, 900],
}

interface CompanionProps {
  pose: CompanionPose
  size?: number
  className?: string
}

let scratch: HTMLCanvasElement | undefined

/**
 * Paints one frame in the artwork's own colours: one pixel per character on a
 * scratch canvas, then scaled onto the slot at its real screen resolution.
 */
function paint(canvas: HTMLCanvasElement, frame: string, palette: string[], pixels: number) {
  const ctx = canvas.getContext('2d')
  scratch ??= document.createElement('canvas')
  const art = scratch.getContext('2d')
  if (!ctx || !art) return
  scratch.width = scratch.height = pixels
  frame.split('\n').forEach((line, y) => {
    for (let x = 0; x < line.length; x++) {
      if (line[x] === ' ') continue
      art.fillStyle = palette[KEYS.indexOf(line[x])]
      art.fillRect(x, y, 1, 1)
    }
  })
  ctx.clearRect(0, 0, canvas.width, canvas.height)
  // Smooth when shrinking so detail survives; crisp blocks if a slot is ever larger than the art.
  ctx.imageSmoothingEnabled = pixels > canvas.width
  ctx.imageSmoothingQuality = 'high'
  ctx.drawImage(scratch, 0, 0, canvas.width, canvas.height)
}

/**
 * The session's body, as pixel art converted from the companion artwork.
 * The pose carries state, so it is decorative here: the state word beside it
 * is what a screen reader announces.
 */
export function Companion({ pose, size = 24, className }: CompanionProps) {
  // shortcut: the pixel ratio is read on render, so a zoom or monitor change shows after the next re-render.
  const device = Math.round(size * (window.devicePixelRatio || 1))
  const pixels = SETS.find((set) => set >= device) ?? SETS[SETS.length - 1]
  const { palette, frames } = COMPANION_ART[pixels][pose]
  const ref = useRef<HTMLCanvasElement>(null)
  const [tick, setTick] = useState(0)
  const index = tick % frames.length

  useEffect(() => {
    if (window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) return
    const timing = FRAME_MS[pose]
    let timer: number
    // Each frame waits its own time, so one timeout per frame rather than a fixed interval.
    const next = (shown: number) => {
      timer = window.setTimeout(() => {
        if (document.hidden) return next(shown)
        setTick(shown + 1)
        next(shown + 1)
      }, timing ? timing[shown % timing.length] : 1000 / FPS[pose])
    }
    next(tick)
    return () => window.clearTimeout(timer)
    // The loop carries its own count; restarting it on every tick would reset the timeout.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [pose])

  useEffect(() => {
    if (ref.current) paint(ref.current, frames[index], palette, pixels)
  }, [frames, index, palette, pixels, device])

  return (
    <canvas
      ref={ref}
      aria-hidden="true"
      data-frame={index}
      width={device}
      height={device}
      className={cn('shrink-0 select-none', className)}
      style={{ width: size, height: size }}
    />
  )
}
