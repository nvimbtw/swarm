import { act, render } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { Companion } from './Companion'
import { COMPANION_ART } from './companion-frames'

describe('Companion', () => {
  afterEach(() => vi.useRealTimers())

  it('keeps every frame of a set the same size so it never jitters', () => {
    for (const pixels of [32, 64, 128] as const) {
      for (const { palette, frames } of Object.values(COMPANION_ART[pixels])) {
        expect(frames).toHaveLength(8)
        for (const frame of frames) {
          const lines = frame.split('\n')
          expect(lines).toHaveLength(pixels)
          for (const line of lines) expect(line).toHaveLength(pixels)
          // Every key points at a real palette colour.
          for (const key of new Set(frame.replace(/\s/g, ''))) {
            expect(palette['0123456789abcdefghijklmnopqrstuvwxyz'.indexOf(key)]).toMatch(/^#[0-9a-f]{6}$/)
          }
        }
      }
    }
  })

  it('plays the frames for its size', () => {
    vi.useFakeTimers()
    const { container } = render(<Companion pose="generating" size={88} />)
    const canvas = container.querySelector('canvas')!
    expect(canvas).toHaveAttribute('aria-hidden', 'true')
    // Drawn at the slot's real screen resolution (jsdom's pixel ratio is 1).
    expect(canvas.width).toBe(88)
    expect(canvas).toHaveAttribute('data-frame', '0')
    act(() => vi.advanceTimersByTime(1000 / 8))
    expect(canvas).toHaveAttribute('data-frame', '1')
  })

  it('holds and rushes the send frames instead of ticking evenly', () => {
    vi.useFakeTimers()
    const { container } = render(<Companion pose="request-sent" size={88} />)
    const canvas = container.querySelector('canvas')!
    // The roll is held up to the pipe well past an even tick...
    act(() => vi.advanceTimersByTime(600))
    expect(canvas).toHaveAttribute('data-frame', '0')
    // ...then sucked in and sent up the pipe in quick steps.
    act(() => vi.advanceTimersByTime(100))
    expect(canvas).toHaveAttribute('data-frame', '1')
    act(() => vi.advanceTimersByTime(160 + 90 + 70))
    expect(canvas).toHaveAttribute('data-frame', '4')
  })
})
