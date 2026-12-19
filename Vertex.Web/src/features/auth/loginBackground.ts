import defaultBackground from '../../assets/login-background.svg'

/**
 * The login screen's background image. To change it, replace `src/assets/login-background.svg`, or import another
 * image from `src/assets` (any format the browser shows: svg, jpg, png, webp) and return it here. Everything reads it
 * through this one function, so a per-user or per-server choice can plug in here later.
 */
export function loginBackground(): string {
    return defaultBackground
}
