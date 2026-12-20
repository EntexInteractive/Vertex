import {useState} from 'react'

/** Opens a `ContextMenu` under a button, e.g. a row's `…` menu. */
export function useMenuAt(): {open: (event: {currentTarget: Element}) => void; at: {x: number; y: number} | undefined; close: () => void} {
    const [at, setAt] = useState<{x: number; y: number}>()
    return {
        at,
        open: event => {
            const box = event.currentTarget.getBoundingClientRect()
            setAt({x: Math.max(8, box.right - 220), y: box.bottom + 4})
        },
        close: () => setAt(undefined),
    }
}
