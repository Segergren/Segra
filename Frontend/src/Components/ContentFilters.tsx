import { useEffect } from 'react';
import { ArrowUpDown, Clock, HardDrive, Search, Timer, Gamepad2 } from 'lucide-react';
import GameFilterDropdown from './GameFilterDropdown';
import GameIcon from './GameIcon';

export type SortOption = 'newest' | 'oldest' | 'size' | 'duration' | 'game';

export const ALL_GAMES = '__all__';
export const IMPORTED = 'Imported';

const ICON_CLASS = 'shrink-0 text-base-content/60';

export interface GameOption {
  key: string;
  name: string;
  icon: string | null;
  count: number;
}

export interface ContentFiltersProps {
  games: GameOption[];
  totalCount: number;
  onGameFilterChange: (selectedGame: string) => void;
  onSortChange: (sortOption: SortOption) => void;
  sectionId: string;
  selectedGame: string;
  sortOption: SortOption;
  searchText: string;
  onSearchChange: (text: string) => void;
}

function GameLabel({ icon, name, count }: { icon: React.ReactNode; name: string; count: number }) {
  return (
    <span className="flex items-center justify-between gap-3 w-full min-w-0">
      <span className="flex items-center gap-2.5 min-w-0">
        {icon}
        <span className="truncate">{name}</span>
      </span>
      <span className="text-xs text-base-content/50 shrink-0">{count}</span>
    </span>
  );
}

export default function ContentFilters({
  games,
  totalCount,
  onGameFilterChange,
  onSortChange,
  sectionId,
  selectedGame,
  sortOption,
  searchText,
  onSearchChange,
}: ContentFiltersProps) {
  // Persist changes to localStorage
  useEffect(() => {
    try {
      localStorage.setItem(`${sectionId}-filters`, JSON.stringify(selectedGame));
      localStorage.setItem(`${sectionId}-sort`, JSON.stringify(sortOption));
      localStorage.setItem(`${sectionId}-search`, JSON.stringify(searchText));
    } catch {
      /* no-op */
    }
  }, [selectedGame, sortOption, searchText, sectionId]);

  const handleSortChange = (option: SortOption) => {
    onSortChange(option);
    // Close the dropdown by blurring the active element (DaisyUI closes on blur)
    try {
      (document.activeElement as HTMLElement)?.blur();
    } catch {
      /* no-op */
    }
  };

  const getSortLabel = (option: SortOption): string => {
    switch (option) {
      case 'newest':
        return 'Newest';
      case 'oldest':
        return 'Oldest';
      case 'size':
        return 'Size';
      case 'duration':
        return 'Duration';
      case 'game':
        return 'Game';
    }
  };

  const gameItems = [
    {
      value: ALL_GAMES,
      label: (
        <GameLabel
          icon={<Gamepad2 size={18} className={ICON_CLASS} />}
          name="All games"
          count={totalCount}
        />
      ),
    },
    ...games.map((g) => ({
      value: g.key,
      label: (
        <GameLabel
          icon={
            <GameIcon
              src={g.icon}
              kind={
                g.key === IMPORTED ? 'import' : g.key === 'Manual Recording' ? 'display' : 'game'
              }
            />
          }
          name={g.name}
          count={g.count}
        />
      ),
    })),
  ];

  return (
    <div className="flex items-center gap-2">
      {/* Search bar */}
      <div className="relative">
        <Search
          size={16}
          className="absolute left-2.5 top-1/2 -translate-y-1/2 text-base-content/60 pointer-events-none"
        />
        <input
          type="text"
          value={searchText}
          onChange={(e) => onSearchChange(e.target.value)}
          placeholder="Search..."
          disabled={totalCount === 0}
          aria-label="Search content"
          className="input input-sm bg-base-300 border border-base-400 h-8 w-44 pl-8 text-sm placeholder:text-base-content/50 focus:border-primary"
        />
      </div>
      {/* Sort dropdown */}
      <div className="dropdown dropdown-end">
        <button
          disabled={totalCount === 0}
          className={`btn btn-sm no-animation btn-secondary border border-base-400 hover:text-primary hover:border-base-400 flex items-center gap-1 text-gray-300 h-8 ${totalCount === 0 ? 'cursor-not-allowed opacity-50' : 'cursor-pointer'}`}
        >
          <ArrowUpDown size={16} />
          {getSortLabel(sortOption)}
        </button>
        <ul
          className="dropdown-content menu bg-base-300 border border-base-400 rounded-box z-999 w-56 p-2 mt-1 shadow"
          tabIndex={0}
        >
          <li>
            <a
              className={`flex w-full items-center gap-2 px-4 py-3 ${
                sortOption === 'newest' ? 'text-primary' : 'text-white'
              } hover:bg-white/5 active:text-primary! active:bg-white/5! rounded-lg transition-all duration-200 hover:pl-5 outline-none`}
              onClick={() => handleSortChange('newest')}
            >
              <Clock size={20} />
              <span>Newest</span>
            </a>
          </li>
          <li>
            <a
              className={`flex w-full items-center gap-2 px-4 py-3 ${
                sortOption === 'oldest' ? 'text-primary' : 'text-white'
              } hover:bg-white/5 active:text-primary! active:bg-white/5! rounded-lg transition-all duration-200 hover:pl-5 outline-none`}
              onClick={() => handleSortChange('oldest')}
            >
              <Clock size={20} />
              <span>Oldest</span>
            </a>
          </li>
          <li>
            <a
              className={`flex w-full items-center gap-2 px-4 py-3 ${
                sortOption === 'size' ? 'text-primary' : 'text-white'
              } hover:bg-white/5 active:text-primary! active:bg-white/5! rounded-lg transition-all duration-200 hover:pl-5 outline-none`}
              onClick={() => handleSortChange('size')}
            >
              <HardDrive size={20} />
              <span>Size</span>
            </a>
          </li>
          <li>
            <a
              className={`flex w-full items-center gap-2 px-4 py-3 ${
                sortOption === 'duration' ? 'text-primary' : 'text-white'
              } hover:bg-white/5 active:text-primary! active:bg-white/5! rounded-lg transition-all duration-200 hover:pl-5 outline-none`}
              onClick={() => handleSortChange('duration')}
            >
              <Timer size={20} />
              <span>Duration</span>
            </a>
          </li>
          <li>
            <a
              className={`flex w-full items-center gap-2 px-4 py-3 ${
                sortOption === 'game' ? 'text-primary' : 'text-white'
              } hover:bg-white/5 active:text-primary! active:bg-white/5! rounded-lg transition-all duration-200 hover:pl-5 outline-none`}
              onClick={() => handleSortChange('game')}
            >
              <Gamepad2 size={20} />
              <span>Game A–Z</span>
            </a>
          </li>
        </ul>
      </div>
      {/* Game filter */}
      <GameFilterDropdown
        items={gameItems}
        value={selectedGame}
        onChange={onGameFilterChange}
        disabled={totalCount === 0}
      />
    </div>
  );
}
