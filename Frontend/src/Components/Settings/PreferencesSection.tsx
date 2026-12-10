import { useState } from 'react';
import { motion } from 'framer-motion';
import { VolumeX, Volume2, SkipBack, SkipForward, Heart } from 'lucide-react';
import { DiscordIcon } from '../icons/BrandIcons';
import WumpusOverlay from './WumpusOverlay';
import CloudBadge from '../CloudBadge';
import DropdownSelect from '../DropdownSelect';
import RangeSlider from '../RangeSlider';
import {
  APP_THEMES,
  CloseButtonAction,
  Settings as SettingsType,
  StartupWindowMode,
} from '../../Models/types';
import { useAppState } from '../../Context/AppStateContext';

// Offsets in px from the Discord icon, fanning upward
const DISCORD_HEARTS = [
  { x: -30, y: -10, scale: 0.9, rotate: -25, delay: 0.05 },
  { x: -20, y: -26, scale: 1.2, rotate: -15, delay: 0 },
  { x: -6, y: -34, scale: 0.8, rotate: -5, delay: 0.1 },
  { x: 8, y: -30, scale: 1.3, rotate: 8, delay: 0.03 },
  { x: 22, y: -24, scale: 0.9, rotate: 18, delay: 0.12 },
  { x: 32, y: -8, scale: 1.1, rotate: 28, delay: 0.07 },
];

interface PreferencesSectionProps {
  settings: SettingsType;
  updateSettings: (updates: Partial<SettingsType>) => void;
}

export default function PreferencesSection({ settings, updateSettings }: PreferencesSectionProps) {
  const appState = useAppState();
  const [draggingSoundVolume, setDraggingSoundVolume] = useState<number | null>(null);
  // Set while the Wumpus clip plays over the window; a new number restarts it
  const [wumpusRun, setWumpusRun] = useState<number | null>(null);
  // Counts the times Discord Rich Presence was switched on here, to replay the icon shake and hearts
  const [discordBurst, setDiscordBurst] = useState(0);
  const soundVolume = draggingSoundVolume ?? settings.soundEffectsVolume;

  const interfaceToggles: {
    key:
      | 'showGameBackground'
      | 'showLiveSessionCard'
      | 'showNewBadgeOnVideos'
      | 'confirmBeforeDeleting'
      | 'showAudioWaveformInTimeline'
      | 'showClipToolsOnClips'
      | 'showVideoNavigation'
      | 'showBookmarksInFullscreen';
    label: React.ReactNode;
    description: React.ReactNode;
  }[] = [
    {
      key: 'showGameBackground',
      label: (
        <>
          Show Game Covers <CloudBadge />
        </>
      ),
      description: 'Shows cover art on the recording card and the game integration cards.',
    },
    {
      key: 'showLiveSessionCard',
      label: 'Show Session Being Recorded',
      description:
        'Shows the session being recorded first in Full Sessions so you can watch and clip it before the recording stops.',
    },
    {
      key: 'showAudioWaveformInTimeline',
      label: 'Show Audio Waveform',
      description: 'Draws the audio waveform along the video editor timeline.',
    },
    {
      key: 'showBookmarksInFullscreen',
      label: 'Show Bookmarks in Fullscreen',
      description: 'Shows bookmarks above the seek bar in the fullscreen video player.',
    },
    {
      key: 'showNewBadgeOnVideos',
      label: 'Show New Badge',
      description: (
        <>
          Marks sessions and replays from the last hour that you haven't opened yet with a
          <span className="badge badge-primary badge-xs text-base-300 mx-1 align-middle relative -top-[1.5px]">
            NEW
          </span>
          badge.
        </>
      ),
    },
    {
      key: 'confirmBeforeDeleting',
      label: 'Confirm Before Deleting',
      description: 'Asks before videos, recovered recordings or game paths are deleted.',
    },
    {
      key: 'showClipToolsOnClips',
      label: 'Show Clip Tools on Clips and Highlights',
      description:
        'Shows the Create Clip and Add Segment buttons when watching a clip or highlight.',
    },
    {
      key: 'showVideoNavigation',
      label: 'Show Previous and Next Video',
      description: (
        <>
          Shows the <SkipBack className="inline w-3.5 h-3.5 align-[-2px]" aria-hidden="true" /> and{' '}
          <SkipForward className="inline w-3.5 h-3.5 align-[-2px]" aria-hidden="true" /> buttons in
          the video player to go to the previous or next video in the list.
        </>
      ),
    },
  ];

  return (
    <>
      <div className="p-4 bg-base-300 rounded-lg shadow-md border border-base-400">
        <h2 className="text-xl font-semibold mb-4">App</h2>
        <div className="grid grid-cols-2 gap-4">
          <div className="form-control">
            <label className="label">
              <span className="label-text text-base-content">Run on Startup</span>
            </label>
            <DropdownSelect
              items={[
                { value: 'Off', label: "Don't Start" },
                { value: 'Minimized', label: 'Start Minimized' },
                { value: 'Normal', label: 'Start as Normal Window' },
              ]}
              value={settings.runOnStartup ? settings.startupWindowMode : 'Off'}
              onChange={(val) =>
                val === 'Off'
                  ? updateSettings({ runOnStartup: false })
                  : updateSettings({
                      runOnStartup: true,
                      startupWindowMode: val as StartupWindowMode,
                    })
              }
            />
          </div>
          <div className="form-control">
            <label className="label">
              <span className="label-text text-base-content">Close Button</span>
            </label>
            <DropdownSelect
              items={[
                {
                  value: 'Minimize',
                  // Linux has no tray; launching Segra again brings the window back
                  label:
                    appState.platform === 'linux'
                      ? 'Keep Running in Background'
                      : 'Minimize to Tray',
                },
                { value: 'Exit', label: 'Close App' },
              ]}
              value={settings.closeButtonAction}
              onChange={(val) => updateSettings({ closeButtonAction: val as CloseButtonAction })}
            />
          </div>
        </div>

        <label className="label mt-4">
          <span className="label-text text-base-content">
            Sound Effects Volume
            {draggingSoundVolume !== null && ` (${Math.round(draggingSoundVolume * 100)}%)`}
          </span>
        </label>
        <div className="flex items-center gap-3">
          <VolumeX className="w-4 h-4 opacity-70 shrink-0" />
          <RangeSlider
            name="soundEffectsVolume"
            min="0"
            max="2"
            step="0.02"
            value={soundVolume}
            onChange={(e) => {
              setDraggingSoundVolume(parseFloat(e.target.value));
            }}
            onMouseDown={(e) => setDraggingSoundVolume(parseFloat(e.currentTarget.value))}
            onMouseUp={(e) => {
              updateSettings({ soundEffectsVolume: parseFloat(e.currentTarget.value) });
              setDraggingSoundVolume(null);
            }}
            onTouchEnd={() => {
              updateSettings({
                soundEffectsVolume: draggingSoundVolume ?? settings.soundEffectsVolume,
              });
              setDraggingSoundVolume(null);
            }}
            className="w-48"
          />
          <Volume2 className="w-4 h-4 opacity-70 shrink-0" />
        </div>

        <label className="flex items-center gap-3 cursor-pointer p-3 mt-4 bg-base-200 rounded-lg border border-base-400">
          <input
            type="checkbox"
            name="discordRichPresence"
            checked={settings.discordRichPresence}
            onChange={(e) => {
              updateSettings({ discordRichPresence: e.target.checked });
              if (!e.target.checked) return;
              setDiscordBurst((count) => count + 1);
              // WebKitGTK does not reliably keep the alpha channel of a WebM
              if (appState.platform !== 'linux') setWumpusRun((run) => (run ?? 0) + 1);
            }}
            className="checkbox checkbox-primary checkbox-sm"
          />
          <div className="min-w-0 flex-1">
            <div className="flex items-center gap-1.5 font-semibold">
              Discord Rich Presence
              <span className="relative inline-flex text-white">
                <motion.span
                  key={discordBurst}
                  className="inline-flex"
                  animate={
                    discordBurst > 0 ? { scale: [1, 1.4, 1], rotate: [0, -14, 12, 0] } : undefined
                  }
                  transition={{ duration: 0.5, ease: 'easeOut' }}
                >
                  <DiscordIcon size={16} aria-hidden="true" />
                </motion.span>
                {/* Hearts fly out of the icon each time the setting is switched on */}
                {discordBurst > 0 && settings.discordRichPresence && (
                  <span
                    key={`hearts-${discordBurst}`}
                    className="pointer-events-none absolute left-1/2 top-1/2"
                    aria-hidden="true"
                  >
                    {DISCORD_HEARTS.map((heart, index) => (
                      <motion.span
                        key={index}
                        className="absolute -ml-[5px] -mt-[5px] text-red-500"
                        initial={{ x: 0, y: 0, scale: 0, opacity: 0 }}
                        animate={{
                          x: heart.x,
                          y: heart.y,
                          scale: [0, heart.scale, heart.scale * 0.7],
                          opacity: [0, 1, 0],
                          rotate: heart.rotate,
                        }}
                        transition={{ duration: 0.9, delay: heart.delay, ease: 'easeOut' }}
                      >
                        <Heart size={10} fill="currentColor" />
                      </motion.span>
                    ))}
                  </span>
                )}
              </span>
            </div>
            <div className="text-sm opacity-70 mt-0.5">
              Shows the game you are recording on your Discord profile. It is one way to support
              Segra, since friends who see it can find the app.
            </div>
          </div>
        </label>
        {wumpusRun !== null && <WumpusOverlay key={wumpusRun} onDone={() => setWumpusRun(null)} />}
      </div>

      <div className="p-4 bg-base-300 rounded-lg shadow-md border border-base-400">
        <h2 className="text-xl font-semibold mb-4">Interface</h2>
        <div className="mb-4">
          <div className="text-sm font-semibold mb-2">Theme</div>
          <div className="grid grid-cols-2 sm:grid-cols-4 gap-2.5">
            {APP_THEMES.map((t) => {
              const selected = (settings.theme || 'segra') === t.id;
              return (
                <button
                  key={t.id}
                  type="button"
                  onClick={() => updateSettings({ theme: t.id })}
                  className={`flex items-center gap-2.5 p-2.5 rounded-lg border text-left transition-colors cursor-pointer bg-base-200 hover:bg-base-100 ${
                    selected ? 'border-primary' : 'border-base-400'
                  }`}
                >
                  <span
                    className="w-5 h-5 rounded-full border border-white/15 shrink-0 flex items-center justify-center"
                    style={{ backgroundColor: t.bg }}
                  >
                    <span
                      className="w-2.5 h-2.5 rounded-full"
                      style={{ backgroundColor: t.primary }}
                    />
                  </span>
                  <span className="font-medium text-sm truncate">{t.label}</span>
                </button>
              );
            })}
          </div>
        </div>
        <div className="grid grid-cols-2 gap-3">
          {interfaceToggles.map(({ key, label, description }) => (
            <label
              key={key}
              className="flex items-center gap-3 cursor-pointer p-3 bg-base-200 rounded-lg border border-base-400"
            >
              <input
                type="checkbox"
                name={key}
                checked={settings[key]}
                onChange={(e) => updateSettings({ [key]: e.target.checked })}
                className="checkbox checkbox-primary checkbox-sm"
              />
              <div>
                <div className="flex items-center gap-1 font-semibold">{label}</div>
                <div className="text-sm opacity-70 mt-0.5">{description}</div>
              </div>
            </label>
          ))}
        </div>
      </div>
    </>
  );
}
