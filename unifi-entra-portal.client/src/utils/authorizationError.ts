/** Why an authorize request failed, as reported by the backend's `error` field (or inferred from the status). */
export type AuthorizationErrorCode = 'not_on_guest_network' | 'device_not_found' | 'client_not_guest' | 'rate_limited' | 'unknown';

/** User-facing copy for an authorization failure, plus whether retrying could plausibly help. */
export interface AuthorizationErrorMessage {
    title: string;
    body: string;
    canRetry: boolean;
}

const KNOWN_CODES: readonly AuthorizationErrorCode[] = ['not_on_guest_network', 'device_not_found', 'client_not_guest'];

/**
 * Extracts the failure reason from a non-OK authorize response. Falls back
 * to 'unknown' for anything unrecognized, including a body that isn't JSON.
 */
export async function readAuthorizationErrorCode(response: Response): Promise<AuthorizationErrorCode> {
    if (response.status === 429) {
        return 'rate_limited';
    }

    try {
        const data = await response.json();
        const code = data?.error as AuthorizationErrorCode | undefined;
        return code && KNOWN_CODES.includes(code) ? code : 'unknown';
    } catch {
        return 'unknown';
    }
}

/**
 * Maps a failure reason to what the visitor sees on the error screen. Kept
 * free of SSID/org names so the copy stays correct for any deployment.
 */
export function describeAuthorizationError(code: AuthorizationErrorCode): AuthorizationErrorMessage {
    switch (code) {
        case 'device_not_found':
            return {
                title: 'Device not registered yet',
                body: "The network hasn't registered your device yet. This usually sorts itself out within a few seconds — please try again.",
                canRetry: true,
            };
        case 'not_on_guest_network':
            return {
                title: 'Not connected to the guest Wi-Fi',
                body: "Guest access only works on the guest Wi-Fi. Please connect to it first, or sign in as a member if you have an account.",
                canRetry: false,
            };
        case 'client_not_guest':
            return {
                title: "This Wi-Fi can't be unlocked here",
                body: "The Wi-Fi your device is connected to isn't set up for this portal. Please reconnect and try again. If it keeps happening, let an administrator know.",
                canRetry: true,
            };
        case 'rate_limited':
            return {
                title: 'Too many attempts',
                body: 'Please wait a minute, then try again.',
                canRetry: true,
            };
        default:
            return {
                title: 'Something went wrong',
                body: 'Something went wrong authorizing your device. Please try again.',
                canRetry: true,
            };
    }
}
