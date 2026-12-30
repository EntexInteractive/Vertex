// Build tools color their output with ANSI escape codes. This turns a line into colored pieces and drops every other
// terminal command (moving the cursor, setting the window title), which means nothing in a log viewer.

export type Piece = {text: string; className?: string; color?: string}

// Built from a string so the pattern has no control characters in it.
const ESC = '\\u001b'
const SEQUENCE = new RegExp(`${ESC}\\[([0-9;:]*)m|${ESC}\\[[0-?]*[ -/]*[@-~]|${ESC}[\\]PX^_][^\\u0007\\u001b]*(?:\\u0007|${ESC}\\\\)?|${ESC}.?`, 'g')

const NAMES = ['black', 'red', 'green', 'yellow', 'blue', 'magenta', 'cyan', 'white']

type Style = {bold: boolean; name?: string; rgb?: string}

/** The line's text without any escape codes. */
export function plainText(line: string): string {
    return line.includes('\u001b') ? line.replace(SEQUENCE, '') : line
}

export function parseAnsi(line: string): Piece[] {
    if (!line.includes('\u001b')) return [{text: line}]

    const pieces: Piece[] = []
    let style: Style = {bold: false}
    let end = 0
    const add = (text: string) => {
        if (text.length === 0) return
        const className = [style.bold ? 'ansi-bold' : '', style.name ? `ansi-${style.name}` : ''].filter(Boolean).join(' ')
        pieces.push({text, className: className || undefined, color: style.rgb})
    }
    for (const match of line.matchAll(SEQUENCE)) {
        add(line.slice(end, match.index))
        end = match.index + match[0].length
        if (match[1] !== undefined) style = applyCodes(style, match[1])
    }
    add(line.slice(end))
    return pieces
}

function applyCodes(style: Style, text: string): Style {
    const codes = text.split(/[;:]/).map(Number)
    let next = {...style}
    for (let i = 0; i < codes.length; i++) {
        const code = codes[i]
        if (code === 0) next = {bold: false}
        else if (code === 1) next.bold = true
        else if (code === 22) next.bold = false
        else if (code === 39) next = {bold: next.bold}
        else if (code >= 30 && code <= 37) next = {bold: next.bold, name: NAMES[code - 30]}
        else if (code >= 90 && code <= 97) next = {bold: next.bold, name: code === 90 ? 'gray' : NAMES[code - 90]}
        else if (code === 38 || code === 48) {
            // 38;5;n or 38;2;r;g;b for the text; 48 is the background, skipped with its numbers.
            const indexed = codes[i + 1] === 5
            const color = indexed ? paletteColor(codes[i + 2]) : {rgb: `rgb(${codes.slice(i + 2, i + 5).map(n => n || 0).join(' ')})`}
            if (code === 38) next = {bold: next.bold, ...color}
            i += indexed ? 2 : 4
        }
    }
    return next
}

/** The terminal's 256-color palette: 16 named colors, a 6×6×6 cube and 24 grays. */
function paletteColor(index: number): Pick<Style, 'name' | 'rgb'> {
    if (!(index >= 0 && index <= 255)) return {}
    if (index < 16) return {name: index === 8 ? 'gray' : NAMES[index % 8]}
    if (index >= 232) {
        const gray = 8 + (index - 232) * 10
        return {rgb: `rgb(${gray} ${gray} ${gray})`}
    }
    const level = (n: number) => (n === 0 ? 0 : 55 + n * 40)
    const cube = index - 16
    return {rgb: `rgb(${level(Math.floor(cube / 36))} ${level(Math.floor(cube / 6) % 6)} ${level(cube % 6)})`}
}
