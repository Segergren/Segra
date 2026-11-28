import { useEffect, useState } from 'react';
import { Recording } from '../Models/types';
import { sendMessageToBackend } from '../Utils/MessageUtils';
import { formatCreatedAt } from '../Utils/ContentFormat';
import { gameIconSource } from '../Utils/GameIconSource';
import { useAppState } from '../Context/AppStateContext';
import { useSettings } from '../Context/SettingsContext';
import GameIcon from './GameIcon';
import { getLiveThumbnail, setLiveThumbnail } from '../Utils/LiveThumbnails';

// The session being recorded; opening it plays a stream-copied snapshot of the file so far
export default function LiveSessionCard({
  recording,
  isFinishing = false,
}: {
  recording: Recording;
  isFinishing?: boolean;
}) {
  const startMs = new Date(recording.startTime).getTime();
  const filePath = recording.filePath;
  const [thumbnailUrl, setThumbnailUrl] = useState(() =>
    filePath ? getLiveThumbnail(filePath) : undefined,
  );
  const [thumbnailLoaded, setThumbnailLoaded] = useState(() => !!thumbnailUrl);
  const [opening, setOpening] = useState(false);
  const { gameList } = useAppState();
  const { games: gameSettings, airplaneMode } = useSettings();
  const iconSrc = gameIconSource(recording.game, undefined, gameList, gameSettings, airplaneMode);
  // Opening usually takes well under a second, so the overlay only shows when it takes longer
  const [showOpening, setShowOpening] = useState(false);
  useEffect(() => {
    if (!opening) {
      setShowOpening(false);
      return;
    }
    const timer = setTimeout(() => setShowOpening(true), 300);
    return () => clearTimeout(timer);
  }, [opening]);

  // The backend captures the frame itself; fetched on mount and again once it reports it ready
  useEffect(() => {
    if (thumbnailUrl || !filePath) return;
    let cancelled = false;
    const load = async () => {
      try {
        const response = await fetch(
          `http://localhost:2222/api/thumbnail?input=${encodeURIComponent(filePath)}&live=1`,
        );
        if (response.status !== 200) return;
        const blob = await response.blob();
        if (cancelled) return;
        const objectUrl = URL.createObjectURL(blob);
        setLiveThumbnail(filePath, objectUrl);
        setThumbnailUrl(objectUrl);
      } catch {
        // Retried on the next LiveThumbnailReady
      }
    };
    const handleMessage = (event: CustomEvent) => {
      if (event.detail?.method === 'LiveThumbnailReady') load();
    };
    window.addEventListener('websocket-message', handleMessage as EventListener);
    load();
    return () => {
      cancelled = true;
      window.removeEventListener('websocket-message', handleMessage as EventListener);
    };
  }, [thumbnailUrl, filePath]);

  useEffect(() => {
    const handleMessage = (event: CustomEvent) => {
      const method = event.detail?.method;
      if (method === 'RecordingSnapshotReady' || method === 'RecordingSnapshotFailed') {
        setOpening(false);
      }
    };
    window.addEventListener('websocket-message', handleMessage as EventListener);
    return () => window.removeEventListener('websocket-message', handleMessage as EventListener);
  }, []);

  return (
    <div
      className={`card card-compact bg-base-300 text-gray-300 w-full ${opening ? 'cursor-default' : 'cursor-pointer'}`}
      onClick={() => {
        if (opening) return;
        setOpening(true);
        sendMessageToBackend('OpenRecordingSnapshot');
      }}
    >
      <figure className="relative aspect-video border border-b-0 border-[#49515b] [background:linear-gradient(#000,#000)_padding-box,linear-gradient(#49515b,#49515b)_border-box]">
        <div
          className={`absolute inset-0 rounded-none bg-base-200/75 transition-opacity duration-200 ${thumbnailLoaded ? 'opacity-0' : 'opacity-100'}`}
        ></div>
        {thumbnailUrl && (
          <img
            src={thumbnailUrl}
            alt="thumbnail"
            className={`w-full h-full object-contain select-none transition-opacity duration-200 ${thumbnailLoaded ? 'opacity-100' : 'opacity-0'}`}
            width={1600}
            height={900}
            draggable={false}
            onLoad={() => setThumbnailLoaded(true)}
          />
        )}
        {!isFinishing && (
          <span className="absolute top-2 left-2 flex items-center gap-1.5 bg-black/75 text-white text-xs px-2 py-1 rounded">
            <span className="h-2 w-2 rounded-full bg-red-500" />
            REC
          </span>
        )}
        {showOpening && (
          <div className="absolute inset-0 bg-black/70 flex items-center justify-center gap-2 text-sm text-white">
            <span className="loading loading-spinner loading-xs" />
            Opening...
          </div>
        )}
      </figure>

      <div className="card-body gap-1 pt-2 border border-t-0 border-[#49515b] rounded-b-[inherit]">
        <div className="flex justify-between items-center">
          <div className="flex items-center gap-2 min-w-0 flex-1">
            <GameIcon
              src={iconSrc}
              kind={recording.game === 'Manual Recording' ? 'display' : 'game'}
            />
            <h2 className="card-title !block truncate min-w-0">{recording.game}</h2>
          </div>
          {/* Same size as the menu button on other cards so the rows line up */}
          <span className="btn btn-ghost btn-sm btn-circle invisible" aria-hidden="true" />
        </div>
        <div className="text-sm text-gray-200">
          {formatCreatedAt(new Date(startMs).toISOString())}
        </div>
      </div>
    </div>
  );
}
