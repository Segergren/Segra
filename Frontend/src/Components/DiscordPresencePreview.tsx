import { useEffect, useMemo, useState } from 'react';
import { Ellipsis, Gamepad2 } from 'lucide-react';
import { useAppState } from '../Context/AppStateContext';
import { useSettings } from '../Context/SettingsContext';
import { gameIconSource } from '../Utils/GameIconSource';
import segraLogo from '../assets/segra-logo.webp';

const FALLBACK_GAME = 'Counter-Strike 2';
// Display recordings and unidentified imports are not games
const NO_GAME = ['Manual Recording', 'Unknown'];

// Discord's own dark theme, so the example reads as a Discord card
const CARD = '#232428';
const TEXT = '#dbdee1';
const MUTED = '#b5bac1';
const GREEN = '#43b581';

const formatElapsed = (ms: number) => {
  const total = Math.max(0, Math.floor(ms / 1000));
  return `${Math.floor(total / 60)}:${String(total % 60).padStart(2, '0')}`;
};

// An example of the activity card friends see on a Discord profile, using the game the user has the most videos of
export default function DiscordPresencePreview() {
  const { content, gameList } = useAppState();
  const { games: gameSettings, airplaneMode, recordingMode } = useSettings();
  const [openedAt] = useState(() => Date.now());
  const [now, setNow] = useState(() => Date.now());
  const [iconFailed, setIconFailed] = useState(false);

  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(timer);
  }, []);

  const example = useMemo(() => {
    const counts = new Map<string, { count: number; igdbId?: number }>();
    for (const item of content) {
      if (!item.game || NO_GAME.includes(item.game)) continue;
      const entry = counts.get(item.game) ?? { count: 0, igdbId: item.igdbId };
      entry.count++;
      counts.set(item.game, entry);
    }
    let best: { game: string; igdbId?: number } = { game: FALLBACK_GAME };
    let bestCount = 0;
    for (const [game, { count, igdbId }] of counts) {
      if (count > bestCount) {
        best = { game, igdbId };
        bestCount = count;
      }
    }
    return best;
  }, [content]);

  const { game, igdbId } = example;
  const listed =
    gameList.find((entry) => igdbId != null && entry.igdbId === igdbId) ??
    gameList.find((entry) => entry.name === game);
  // Like the real presence: a game without a Discord icon shows the Segra logo on its own
  const hasGameIcon = !!listed?.icon;
  const icon = iconFailed
    ? null
    : gameIconSource(game, igdbId, gameList, gameSettings, airplaneMode);
  const verb = recordingMode === 'Buffer' ? 'Clipping' : 'Recording';

  return (
    <div
      className="rounded-lg p-3 select-none"
      style={{ backgroundColor: CARD, color: TEXT }}
      aria-hidden="true"
    >
      <div className="flex items-center justify-between mb-2">
        <span className="text-xs font-semibold">Playing</span>
        <Ellipsis size={18} style={{ color: MUTED }} />
      </div>
      <div className="flex items-center gap-3">
        <div className="relative shrink-0">
          {!hasGameIcon ? (
            <img src={segraLogo} alt="" draggable={false} className="w-16 h-16 rounded-lg" />
          ) : icon ? (
            <img
              src={icon}
              alt=""
              draggable={false}
              className="w-16 h-16 rounded-lg object-cover"
              onError={() => setIconFailed(true)}
            />
          ) : (
            <div className="w-16 h-16 rounded-lg bg-black/40 flex items-center justify-center">
              <Gamepad2 size={32} style={{ color: MUTED }} />
            </div>
          )}
          {hasGameIcon && (
            <img
              src={segraLogo}
              alt=""
              draggable={false}
              className="absolute -right-2 -bottom-2 w-7 h-7 rounded-full"
              style={{ border: `3px solid ${CARD}`, backgroundColor: CARD }}
            />
          )}
        </div>
        <div className="min-w-0 text-sm leading-snug">
          <div className="font-semibold text-white truncate">{game} with Segra</div>
          <div className="truncate">
            {verb} {game}
          </div>
          <div className="truncate">Segra.tv</div>
          <div
            className="flex items-center gap-1.5 font-medium tabular-nums mt-0.5"
            style={{ color: GREEN }}
          >
            {/* A solid controller with the d-pad and buttons cut out, like Discord's */}
            <svg width="16" height="16" viewBox="0 0 24 24" aria-hidden="true">
              <path
                fill="currentColor"
                d="M17.32 5H6.68a4 4 0 0 0-3.978 3.59c-.006.052-.01.101-.017.152C2.604 9.416 2 14.456 2 16a3 3 0 0 0 3 3c1 0 1.5-.5 2-1l1.414-1.414A2 2 0 0 1 9.828 16h4.344a2 2 0 0 1 1.414.586L17 18c.5.5 1 1 2 1a3 3 0 0 0 3-3c0-1.545-.604-6.584-.685-7.258-.007-.05-.011-.1-.017-.151A4 4 0 0 0 17.32 5z"
              />
              <g stroke={CARD} strokeWidth="2" strokeLinecap="round">
                <line x1="6" x2="10" y1="11" y2="11" />
                <line x1="8" x2="8" y1="9" y2="13" />
                <line x1="15" x2="15.01" y1="12" y2="12" />
                <line x1="18" x2="18.01" y1="10" y2="10" />
              </g>
            </svg>
            {formatElapsed(now - openedAt)}
          </div>
        </div>
      </div>
    </div>
  );
}
