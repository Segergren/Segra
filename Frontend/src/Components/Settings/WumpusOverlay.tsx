import { createPortal } from 'react-dom';
import wumpus from '../../assets/discord-wumpus.webm';

// The clip is a 16:9 frame cut off just below the resting coin, so the coin sits on its bottom edge
const KEPT_HEIGHT = 910 / 1080;

// Plays the transparent Wumpus clip once over the whole window, without blocking clicks
export default function WumpusOverlay({ onDone }: { onDone: () => void }) {
  return createPortal(
    <div className="fixed inset-0 z-[9999] pointer-events-none overflow-hidden" aria-hidden="true">
      <video
        src={wumpus}
        className="absolute left-1/2 bottom-0 max-w-none -translate-x-1/2"
        style={{
          height: `calc(max(100vh, 56.25vw) * ${KEPT_HEIGHT})`,
          aspectRatio: '1920 / 910',
        }}
        autoPlay
        muted
        playsInline
        onEnded={onDone}
        onError={onDone}
      />
    </div>,
    document.body,
  );
}
