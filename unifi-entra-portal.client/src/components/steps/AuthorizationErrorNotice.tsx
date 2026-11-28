import { describeAuthorizationError, type AuthorizationErrorCode } from '../../utils/authorizationError';
import { NoticeStep } from './NoticeStep';

interface AuthorizationErrorNoticeProps {
    /** Kicker label for the top row, e.g. "Guest access". */
    kicker: string;
    /** Why authorization failed; null falls back to the generic message. */
    errorCode: AuthorizationErrorCode | null;
    /** Leaves the current flow. */
    onClose: () => void;
    /** Re-runs the authorization. Only offered for failures where retrying could help. */
    onRetry: () => void;
}

/**
 * Error screen for a failed device authorization on either path: picks the
 * copy matching the backend's error code and offers "Try again" whenever a
 * retry could plausibly succeed (e.g. not for a device on the wrong Wi-Fi).
 */
export function AuthorizationErrorNotice({ kicker, errorCode, onClose, onRetry }: AuthorizationErrorNoticeProps) {
    const { title, body, canRetry } = describeAuthorizationError(errorCode ?? 'unknown');

    return (
        <NoticeStep
            kicker={kicker}
            onClose={onClose}
            title={title}
            body={body}
            actionLabel={canRetry ? 'Try again' : undefined}
            onAction={canRetry ? onRetry : undefined}
        />
    );
}
