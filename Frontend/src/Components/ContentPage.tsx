import { useAppState } from '../Context/AppStateContext';
import ContentCard from './ContentCard';
import { useSelectedVideo } from '../Context/SelectedVideoContext';
import { Content, ContentType } from '../Models/types';
import { useScroll } from '../Context/ScrollContext';
import { useLayoutEffect, useRef, useState, useMemo, useEffect, useCallback } from 'react';
import type { LucideIcon } from 'lucide-react';
import { FileUp, Merge, Trash2 } from 'lucide-react';
import { AnimatePresence, motion } from 'framer-motion';
import { sendMessageToBackend } from '../Utils/MessageUtils';
import ContentFilters, { ALL_GAMES, GameOption, IMPORTED, SortOption } from './ContentFilters';
import { useSettings } from '../Context/SettingsContext';
import { gameIconSource } from '../Utils/GameIconSource';
import { useModal } from '../Context/ModalContext';
import { useImports } from '../Context/ImportContext';
import Button from './Button';
import MergeModal from './MergeModal';
import EmptyLibraryState from './EmptyLibraryState';
import { useDeleteConfirmation } from '../Hooks/useDeleteConfirmation';

// Imports that carried no Segra metadata have no game, so they are only listed under Imported
const isUnknownImport = (item: Content) => item.isImported && item.game === 'Unknown';

// Escape a filename for use inside a CSS attribute-selector string. Windows
// filenames can't contain " or \, but escape defensively all the same.
const escapeAttrValue = (value: string) => value.replace(/["\\]/g, '\\$&');

interface ContentPageProps {
  contentType: ContentType;
  sectionId: string;
  title: string;
  Icon: LucideIcon;
  progressItems?: Record<string, any>; // For AI highlights or clipping progress
  isProgressVisible?: boolean;
  progressCardElement?: React.ReactNode; // Direct element instead of component
}

export default function ContentPage({
  contentType,
  sectionId,
  title,
  Icon,
  progressItems = {},
  isProgressVisible = false,
  progressCardElement,
}: ContentPageProps) {
  const state = useAppState();
  const { setSelectedVideo } = useSelectedVideo();
  const { scrollPositions, setScrollPosition } = useScroll();
  const { isModalOpen, openModal, closeModal } = useModal();
  const confirmDelete = useDeleteConfirmation();
  const { imports } = useImports();
  const containerRef = useRef<HTMLDivElement>(null);
  const isSettingScroll = useRef(false);

  // When a single-file import finishes, scroll the freshly imported card into
  // view. The completed import message doesn't carry the stored filename, so we
  // snapshot the current items and diff once the reloaded content arrives.
  const handledImportIdsRef = useRef<Set<string>>(new Set());
  const importSnapshotRef = useRef<Set<string> | null>(null);

  const [selectedItems, setSelectedItems] = useState<Set<string>>(new Set());
  const [isCtrlPressed, setIsCtrlPressed] = useState(false);
  const [highlightedContentId, setHighlightedContentId] = useState<string | null>(null);
  const highlightTimeoutRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  const contentItems = useMemo(
    () => state.content.filter((video) => video.type === contentType),
    [state.content, contentType],
  );
  const { games: gameSettings, airplaneMode } = useSettings();
  const [selectedGame, setSelectedGame] = useState<string>(() => {
    try {
      const saved = JSON.parse(localStorage.getItem(`${sectionId}-filters`) ?? 'null');
      // Older versions stored a multi-select array
      if (Array.isArray(saved)) return saved.length === 1 ? saved[0] : ALL_GAMES;
      return typeof saved === 'string' ? saved : ALL_GAMES;
    } catch {
      return ALL_GAMES;
    }
  });

  const [sortOption, setSortOption] = useState<SortOption>(() => {
    try {
      const saved = localStorage.getItem(`${sectionId}-sort`);
      return saved ? JSON.parse(saved) : 'newest';
    } catch {
      return 'newest';
    }
  });

  const gameOptions = useMemo(() => {
    const iconFor = (item: Content) =>
      gameIconSource(item.game, item.igdbId, state.gameList, gameSettings, airplaneMode);

    const options = new Map<string, GameOption>();
    for (const item of contentItems) {
      if (isUnknownImport(item)) continue;
      const existing = options.get(item.game);
      if (existing) existing.count++;
      else
        options.set(item.game, { key: item.game, name: item.game, icon: iconFor(item), count: 1 });
    }
    const sorted = [...options.values()].sort(
      (a, b) => b.count - a.count || a.name.localeCompare(b.name),
    );

    const importedCount = contentItems.filter((item) => item.isImported).length;
    return importedCount > 0
      ? [...sorted, { key: IMPORTED, name: 'Imported', icon: null, count: importedCount }]
      : sorted;
  }, [contentItems, state.gameList, gameSettings, airplaneMode]);

  useEffect(() => {
    if (selectedGame !== ALL_GAMES && !gameOptions.some((g) => g.key === selectedGame)) {
      setSelectedGame(ALL_GAMES);
    }
  }, [gameOptions, selectedGame]);

  const filteredItems = useMemo(() => {
    let filtered = [...contentItems];

    if (selectedGame !== ALL_GAMES) {
      filtered = filtered.filter((item) =>
        selectedGame === IMPORTED
          ? item.isImported
          : !isUnknownImport(item) && item.game === selectedGame,
      );
    }

    const byOption = (a: (typeof filtered)[number], b: (typeof filtered)[number]) => {
      switch (sortOption) {
        case 'newest':
          return new Date(b.createdAt).getTime() - new Date(a.createdAt).getTime();
        case 'oldest':
          return new Date(a.createdAt).getTime() - new Date(b.createdAt).getTime();
        case 'size':
          return (b.fileSizeKb ?? 0) - (a.fileSizeKb ?? 0);
        case 'duration': {
          const toSecs = (dur: string) =>
            dur.split(':').reduce((acc, t) => 60 * acc + (parseInt(t, 10) || 0), 0);
          return toSecs(b.duration) - toSecs(a.duration);
        }
        case 'game': {
          const byGame = a.game.localeCompare(b.game);
          return byGame !== 0
            ? byGame
            : new Date(b.createdAt).getTime() - new Date(a.createdAt).getTime();
        }
        default:
          return 0;
      }
    };

    // A compressed copy shares its original's date, so ties put the compressed copy first
    filtered.sort((a, b) => byOption(a, b) || Number(b.compressed) - Number(a.compressed));

    return filtered;
  }, [contentItems, selectedGame, sortOption]);

  const handleGameFilterChange = (game: string) => {
    setSelectedGame(game);
    setSelectedItems(new Set());
  };

  const handleSortChange = (option: SortOption) => {
    setSortOption(option);
    localStorage.setItem(`${sectionId}-sort`, JSON.stringify(option));
  };

  const handleCardClick = useCallback(
    (video: Content, event?: React.MouseEvent) => {
      if (event?.ctrlKey || isCtrlPressed) {
        setSelectedItems((prev) => {
          const newSet = new Set(prev);
          if (newSet.has(video.id)) {
            newSet.delete(video.id);
          } else {
            newSet.add(video.id);
          }
          return newSet;
        });
      } else {
        if (selectedItems.size === 0) {
          // Remembered so the card can be highlighted when coming back from the video view
          sessionStorage.setItem(`lastOpened-${sectionId}`, video.id);
          setSelectedVideo(
            video,
            filteredItems.map((item) => item.id),
          );
        } else {
          setSelectedItems(new Set());
        }
      }
    },
    [isCtrlPressed, selectedItems.size, setSelectedVideo, filteredItems],
  );

  const handleDeleteSelected = useCallback(() => {
    if (selectedItems.size === 0) return;

    const ids = Array.from(selectedItems);

    const count = ids.length;
    confirmDelete({
      title: `Delete ${count} ${count === 1 ? 'item' : 'items'}?`,
      description: `Are you sure you want to permanently delete the selected ${count === 1 ? 'item' : `${count} items`}?\n\nThis action cannot be undone.`,
      onConfirm: () => {
        sendMessageToBackend('DeleteMultipleContent', { Ids: ids });
        setSelectedItems(new Set());
      },
    });
  }, [selectedItems, confirmDelete]);

  // Whether a selection can be merged without re-encoding, keyed by its sorted ids
  const [mergeChecks, setMergeChecks] = useState<Record<string, boolean>>({});
  const requestedMergeChecks = useRef(new Set<string>());
  const selectionKey = useMemo(() => [...selectedItems].sort().join(','), [selectedItems]);
  const mergeIsFast: boolean | undefined = mergeChecks[selectionKey];

  useEffect(() => {
    if (selectedItems.size < 2 || requestedMergeChecks.current.has(selectionKey)) return;
    const timer = setTimeout(() => {
      requestedMergeChecks.current.add(selectionKey);
      sendMessageToBackend('CheckMerge', { Ids: selectionKey.split(',') });
    }, 200);
    return () => clearTimeout(timer);
  }, [selectionKey, selectedItems.size]);

  useEffect(() => {
    const handleMergeCheck = (event: CustomEvent<{ method: string; content: any }>) => {
      if (event.detail.method !== 'MergeCheck') return;
      const { ids, fast } = event.detail.content as { ids: string[]; fast: boolean };
      setMergeChecks((prev) => ({ ...prev, [[...ids].sort().join(',')]: fast }));
    };
    window.addEventListener('websocket-message', handleMergeCheck as EventListener);
    return () => window.removeEventListener('websocket-message', handleMergeCheck as EventListener);
  }, []);

  // Re-encoding hours of video takes far too long, so sessions only merge when they can be copied
  const isSessionPage = contentType === 'Session';
  const isMergeDisabled = selectedItems.size < 2 || (isSessionPage && mergeIsFast !== true);
  const mergeHint =
    selectedItems.size < 2
      ? 'Select at least two to merge'
      : mergeIsFast !== false
        ? undefined
        : isSessionPage
          ? 'These were recorded with different video or audio settings. Merging them would mean re-encoding, which takes too long for full sessions.'
          : 'These were recorded with different video settings, so they get re-encoded with your clip settings.';

  const handleMergeSelected = () => {
    const items = contentItems
      .filter((item) => selectedItems.has(item.id))
      .sort((a, b) => new Date(a.createdAt).getTime() - new Date(b.createdAt).getTime());
    if (items.length < 2) return;

    openModal(
      <MergeModal
        items={items}
        slow={mergeIsFast === false}
        onMerge={(ids) => {
          sendMessageToBackend('MergeContent', { Ids: ids });
          setSelectedItems(new Set());
          closeModal();
        }}
        onClose={closeModal}
      />,
      { size: 'lg' },
    );
  };

  useEffect(() => {
    const handleKeyDown = (e: KeyboardEvent) => {
      if (isModalOpen) return;
      if (e.target instanceof HTMLInputElement || e.target instanceof HTMLTextAreaElement) return;

      if (e.key === 'Control') {
        setIsCtrlPressed(true);
      }

      if (e.ctrlKey && e.key === 'a') {
        e.preventDefault();
        if (selectedItems.size === filteredItems.length && filteredItems.length > 0) {
          setSelectedItems(new Set());
        } else {
          setSelectedItems(new Set(filteredItems.map((item) => item.id)));
        }
      }

      if (e.key === 'Escape') {
        setSelectedItems(new Set());
      }

      if (e.key === 'Delete' && selectedItems.size > 0) {
        e.preventDefault();
        handleDeleteSelected();
      }
    };

    const handleKeyUp = (e: KeyboardEvent) => {
      if (e.key === 'Control') {
        setIsCtrlPressed(false);
      }
    };

    const handleBlur = () => {
      setIsCtrlPressed(false);
    };

    window.addEventListener('keydown', handleKeyDown);
    window.addEventListener('keyup', handleKeyUp);
    window.addEventListener('blur', handleBlur);

    return () => {
      window.removeEventListener('keydown', handleKeyDown);
      window.removeEventListener('keyup', handleKeyUp);
      window.removeEventListener('blur', handleBlur);
    };
  }, [selectedItems, filteredItems, isModalOpen, handleDeleteSelected]);

  const prevContentIdsRef = useRef<string>('');

  useEffect(() => {
    const currentKey = contentItems.map((item) => item.id).join(',');

    if (currentKey === prevContentIdsRef.current) return;
    prevContentIdsRef.current = currentKey;

    const validIds = new Set(contentItems.map((item) => item.id));

    setSelectedItems((prev) => {
      let hasInvalid = false;
      prev.forEach((id) => {
        if (!validIds.has(id)) {
          hasInvalid = true;
        }
      });
      if (!hasInvalid) return prev; // Return same reference if nothing changed

      const newSet = new Set<string>();
      prev.forEach((id) => {
        if (validIds.has(id)) {
          newSet.add(id);
        }
      });
      return newSet;
    });
  }, [contentItems]);

  // Detect a single-file import completing and remember the items that existed
  // just before its reloaded content arrives.
  useEffect(() => {
    for (const importItem of Object.values(imports)) {
      if (
        importItem.status === 'done' &&
        importItem.totalFiles === 1 &&
        !handledImportIdsRef.current.has(importItem.id)
      ) {
        handledImportIdsRef.current.add(importItem.id);
        importSnapshotRef.current = new Set(contentItems.map((item) => item.id));
      }
    }
  }, [imports, contentItems]);

  // Once the reloaded content includes the newly imported item, scroll to it.
  useEffect(() => {
    const snapshot = importSnapshotRef.current;
    if (!snapshot) return;

    const newItem = contentItems.find((item) => item.isImported && !snapshot.has(item.id));
    if (!newItem) return; // Reloaded content hasn't arrived yet

    importSnapshotRef.current = null;

    // Pulse the card border twice to draw the eye to it (2x0.9s).
    setHighlightedContentId(newItem.id);
    if (highlightTimeoutRef.current) clearTimeout(highlightTimeoutRef.current);
    highlightTimeoutRef.current = setTimeout(() => setHighlightedContentId(null), 2600);

    requestAnimationFrame(() => {
      containerRef.current
        ?.querySelector(`[data-content-id="${escapeAttrValue(newItem.id)}"]`)
        ?.scrollIntoView({ behavior: 'smooth', block: 'center' });
    });
  }, [contentItems]);

  // The grid remounts when navigating back from the video view. Highlight the
  // last opened card and scroll to it if the restored scroll position left it off screen.
  const lastOpenedRestoredRef = useRef(false);

  // Start the pulse as soon as the section is known, without waiting for the reloaded
  // content, so the animation begins right when the grid paints. The effect below
  // re-arms it once the card is actually found (and scrolls to it if off screen).
  useEffect(() => {
    const lastId = sessionStorage.getItem(`lastOpened-${sectionId}`);
    if (!lastId) return;

    setHighlightedContentId(lastId);
    if (highlightTimeoutRef.current) clearTimeout(highlightTimeoutRef.current);
    highlightTimeoutRef.current = setTimeout(() => setHighlightedContentId(null), 2600);
  }, [sectionId]);

  useEffect(() => {
    if (lastOpenedRestoredRef.current || contentItems.length === 0) return;
    lastOpenedRestoredRef.current = true;

    const lastId = sessionStorage.getItem(`lastOpened-${sectionId}`);
    if (!lastId) return;
    const item = contentItems.find((i) => i.id === lastId);
    if (!item) return; // Deleted since it was last opened

    // Same pulse as a freshly imported card to draw the eye to it.
    setHighlightedContentId(lastId);
    if (highlightTimeoutRef.current) clearTimeout(highlightTimeoutRef.current);
    highlightTimeoutRef.current = setTimeout(() => setHighlightedContentId(null), 2600);

    requestAnimationFrame(() => {
      const el = containerRef.current?.querySelector(
        `[data-content-id="${escapeAttrValue(lastId)}"]`,
      );
      if (!el || !containerRef.current) return;
      // Only scroll when the restored position doesn't already show the card
      const cardRect = el.getBoundingClientRect();
      const viewRect = containerRef.current.getBoundingClientRect();
      const offScreen = cardRect.top < viewRect.top || cardRect.bottom > viewRect.bottom;
      if (offScreen) el.scrollIntoView({ behavior: 'smooth', block: 'center' });
    });
  }, [contentItems, sectionId]);

  useEffect(() => {
    return () => {
      if (highlightTimeoutRef.current) clearTimeout(highlightTimeoutRef.current);
    };
  }, []);

  useLayoutEffect(() => {
    const position =
      sectionId === 'clips'
        ? scrollPositions.clips
        : sectionId === 'highlights'
          ? scrollPositions.highlights
          : sectionId === 'replayBuffer'
            ? scrollPositions.replayBuffer
            : sectionId === 'sessions'
              ? scrollPositions.sessions
              : 0;

    if (containerRef.current && position > 0) {
      isSettingScroll.current = true;
      containerRef.current.scrollTop = position;
      setTimeout(() => {
        isSettingScroll.current = false;
      }, 100);
    }
  }, []); // Only run on mount

  const scrollTimeout = useRef<ReturnType<typeof setTimeout> | null>(null);

  const handleScroll = () => {
    if (containerRef.current && !isSettingScroll.current) {
      if (scrollTimeout.current) {
        clearTimeout(scrollTimeout.current);
      }

      scrollTimeout.current = setTimeout(() => {
        const currentPos = containerRef.current?.scrollTop;
        if (currentPos === undefined) return;

        const pageKey =
          sectionId === 'clips'
            ? 'clips'
            : sectionId === 'highlights'
              ? 'highlights'
              : sectionId === 'replayBuffer'
                ? 'replayBuffer'
                : sectionId === 'sessions'
                  ? 'sessions'
                  : null;

        if (pageKey) {
          setScrollPosition(pageKey, currentPos);
        }
      }, 500);
    }
  };

  const [marqueeRect, setMarqueeRect] = useState<{
    left: number;
    top: number;
    width: number;
    height: number;
  } | null>(null);

  const handleMarqueeMouseDown = (e: React.MouseEvent) => {
    const container = containerRef.current;
    if (!container || e.button !== 0) return;

    const target = e.target as HTMLElement;
    if (
      target.closest(
        '[data-content-id], button, input, select, a, .dropdown, .menu, [data-marquee-ignore]',
      )
    ) {
      return;
    }

    const startRect = container.getBoundingClientRect();
    if (e.clientX - startRect.left >= container.clientWidth) return; // Scrollbar

    e.preventDefault();
    // preventDefault stops the browser's focus change, so close any focus-based dropdown manually.
    (document.activeElement as HTMLElement | null)?.blur();

    const drag = {
      anchorX: e.clientX - startRect.left + container.scrollLeft,
      anchorY: e.clientY - startRect.top + container.scrollTop,
      startClientX: e.clientX,
      startClientY: e.clientY,
      clientX: e.clientX,
      clientY: e.clientY,
      baseSelection: e.ctrlKey ? new Set(selectedItems) : new Set<string>(),
      additive: e.ctrlKey,
      didDrag: false,
      raf: 0,
    };

    const clamp = (value: number, min: number, max: number) => Math.min(Math.max(value, min), max);

    const update = () => {
      const c = containerRef.current;
      if (!c) return;
      const cRect = c.getBoundingClientRect();

      // Auto-scroll when dragging near the top or bottom edge
      const zone = 48;
      const offsetY = drag.clientY - cRect.top;
      if (offsetY < zone) {
        c.scrollTop -= Math.min(24, Math.ceil((zone - offsetY) / 4));
      } else if (offsetY > c.clientHeight - zone) {
        c.scrollTop += Math.min(24, Math.ceil((offsetY - (c.clientHeight - zone)) / 4));
      }

      const x = clamp(drag.clientX - cRect.left, 0, c.clientWidth) + c.scrollLeft;
      const y = clamp(drag.clientY - cRect.top, 0, c.clientHeight) + c.scrollTop;
      const left = Math.min(drag.anchorX, x);
      const top = Math.min(drag.anchorY, y);
      const width = Math.abs(drag.anchorX - x);
      const height = Math.abs(drag.anchorY - y);
      setMarqueeRect({ left, top, width, height });

      const ids = new Set(drag.baseSelection);
      c.querySelectorAll('[data-content-id]').forEach((el) => {
        const r = el.getBoundingClientRect();
        const elLeft = r.left - cRect.left + c.scrollLeft;
        const elTop = r.top - cRect.top + c.scrollTop;
        const intersects =
          left < elLeft + r.width &&
          left + width > elLeft &&
          top < elTop + r.height &&
          top + height > elTop;
        if (intersects) {
          const id = el.getAttribute('data-content-id');
          if (id) ids.add(id);
        }
      });
      setSelectedItems(ids);
    };

    const tick = () => {
      if (drag.didDrag) update();
      drag.raf = requestAnimationFrame(tick);
    };
    drag.raf = requestAnimationFrame(tick);

    const finish = (fromMouseUp: boolean) => {
      cancelAnimationFrame(drag.raf);
      window.removeEventListener('mousemove', handleMove);
      window.removeEventListener('mouseup', handleUp);
      window.removeEventListener('blur', handleWindowBlur);
      setMarqueeRect(null);
      // A plain click on the background (no drag) clears the selection
      if (fromMouseUp && !drag.didDrag && !drag.additive) {
        setSelectedItems(new Set());
      }
    };

    const handleMove = (ev: MouseEvent) => {
      drag.clientX = ev.clientX;
      drag.clientY = ev.clientY;
      if (!drag.didDrag) {
        const dx = ev.clientX - drag.startClientX;
        const dy = ev.clientY - drag.startClientY;
        if (dx * dx + dy * dy >= 16) drag.didDrag = true;
      }
    };

    const handleUp = () => finish(true);
    const handleWindowBlur = () => finish(false);

    window.addEventListener('mousemove', handleMove);
    window.addEventListener('mouseup', handleUp);
    window.addEventListener('blur', handleWindowBlur);
  };

  const progressValues = Object.values(progressItems);
  const hasProgress = progressValues.length > 0;

  const iconByGame = new Map(gameOptions.map((g) => [g.key, g.icon]));
  const gameIconFor = (video: Content) => ({
    src: iconByGame.get(video.game) ?? null,
    kind: isUnknownImport(video)
      ? ('import' as const)
      : video.game === 'Manual Recording'
        ? ('display' as const)
        : ('game' as const),
  });

  return (
    <div
      ref={containerRef}
      className="relative p-5 space-y-6 overflow-y-scroll h-full bg-base-200 overflow-x-hidden"
      onScroll={handleScroll}
      onMouseDown={handleMarqueeMouseDown}
    >
      <div className="flex justify-between items-center mb-4">
        <div className="flex items-center gap-3">
          <h1 className="text-[1.75rem] font-bold">{title}</h1>
        </div>
        <div className="flex items-center gap-2">
          {(sectionId === 'sessions' || sectionId === 'replayBuffer') && (
            <Button
              variant="primary"
              size="sm"
              className="no-animation h-8 gap-1"
              onClick={() => sendMessageToBackend('ImportFile', { sectionId })}
            >
              <FileUp size={16} />
              Import
            </Button>
          )}
          <ContentFilters
            games={gameOptions}
            totalCount={contentItems.length}
            onGameFilterChange={handleGameFilterChange}
            onSortChange={handleSortChange}
            sectionId={sectionId}
            selectedGame={selectedGame}
            sortOption={sortOption}
          />
        </div>
      </div>

      {contentItems.length > 0 || hasProgress ? (
        <div className="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 min-[90rem]:grid-cols-4 min-[112.5rem]:grid-cols-5 gap-4">
          {isProgressVisible && progressCardElement}

          {filteredItems.map((video) => (
            <ContentCard
              key={video.id}
              content={video}
              onClick={(v, e) => handleCardClick(v, e)}
              type={contentType}
              isSelected={selectedItems.has(video.id)}
              isSelectionMode={isCtrlPressed || selectedItems.size > 0 || marqueeRect !== null}
              isHighlighted={video.id === highlightedContentId}
              gameIcon={gameIconFor(video)}
            />
          ))}
        </div>
      ) : (
        <EmptyLibraryState contentType={contentType} Icon={Icon} />
      )}

      {marqueeRect && (
        <div
          className="absolute z-40 pointer-events-none border border-primary bg-primary/10 rounded-sm"
          style={{
            left: marqueeRect.left,
            top: marqueeRect.top,
            width: marqueeRect.width,
            height: marqueeRect.height,
            margin: 0,
          }}
        />
      )}

      <AnimatePresence>
        {selectedItems.size > 0 && (
          <motion.div
            initial={{ opacity: 0, y: marqueeRect ? 0 : 50 }}
            animate={{ opacity: 1, y: 0 }}
            exit={{ opacity: 0, y: marqueeRect ? 0 : 50 }}
            transition={{ duration: 0.2 }}
            data-marquee-ignore
            className="fixed bottom-3 left-1/2 -translate-x-1/2 bg-base-300 border border-base-400 rounded-xl px-4 py-2 flex items-center gap-3 shadow-lg z-50"
          >
            <span className="text-sm text-gray-300">{selectedItems.size} Selected</span>
            <span
              className={`inline-flex ${mergeHint ? 'tooltip tooltip-top tooltip-primary [&::before]:delay-200 [&::after]:delay-200' : ''}`}
              data-tip={mergeHint}
            >
              <Button
                variant="primary"
                size="sm"
                className="h-8"
                disabled={isMergeDisabled}
                onClick={handleMergeSelected}
              >
                <Merge size={16} />
                {mergeIsFast === false && !isSessionPage ? 'Merge (slow)' : 'Merge'}
              </Button>
            </span>
            <Button variant="danger" size="sm" className="h-8" onClick={handleDeleteSelected}>
              <Trash2 size={16} />
              Delete
            </Button>
            <Button
              variant="primary"
              size="sm"
              className="h-8"
              onClick={() => setSelectedItems(new Set())}
            >
              Cancel
            </Button>
          </motion.div>
        )}
      </AnimatePresence>
    </div>
  );
}
