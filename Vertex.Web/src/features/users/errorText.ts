import {HostError} from '../../host/client'

/** The message to show for a failed call. */
export function errorText(error: unknown): string {
    return error instanceof HostError ? error.message : String(error)
}
