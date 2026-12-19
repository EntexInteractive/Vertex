/**
 * The login screen's background image, or undefined for the app's own background (the welcome screen's purple glow
 * over the branch graph's dot grid). To use an image, put it in `src/assets` (svg, jpg, png or webp) and return it:
 *
 *     import background from '../../assets/login-background.jpg'
 *     export function loginBackground(): string | undefined { return background }
 *
 * Everything reads it through this one function, so a per-user or per-server choice can plug in here later.
 */
export function loginBackground(): string | undefined {
    return undefined
}
