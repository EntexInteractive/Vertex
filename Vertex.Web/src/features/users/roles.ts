/** The role pill for a user: disabled, server admin, service account or plain user. */
export function roleOf(user: {disabled: boolean; isAdmin: boolean; isService: boolean}): {label: string; tone: string; title: string} {
    if (user.disabled) return {label: 'Disabled', tone: 'disabled', title: "Can't log in"}
    if (user.isAdmin) return {label: 'Server admin', tone: 'admin', title: 'Manages users and has admin access to every project'}
    if (user.isService) return {label: 'Service', tone: 'service', title: 'A service account for a program, with a token from vx service'}
    return {label: 'User', tone: 'user', title: 'Sees the projects they or their groups are granted'}
}
