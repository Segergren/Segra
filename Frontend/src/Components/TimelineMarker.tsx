import { useState } from 'react';
import type { LucideIcon } from 'lucide-react';
import { Bookmark } from '../Models/types';

const DEFAULT_COLOR = '#EFAF2B';

// A bookmark is drawn as the integration that made it described it, so this needs no change per game
export function MarkerIcon({
  bookmark,
  fallback: Icon,
}: {
  bookmark: Bookmark;
  fallback: LucideIcon; // The type's icon, for bookmarks without one of their own or when it is gone
}) {
  const [failed, setFailed] = useState(false);
  const color = bookmark.color ?? DEFAULT_COLOR;

  if (bookmark.icon && !failed) {
    // Dark behind the icon, some are drawn in white
    return (
      <span
        className="bg-[#25272e] border-2 w-[22px] h-[22px] rounded-full overflow-hidden flex items-center justify-center"
        style={{ borderColor: color }}
      >
        <img
          src={`http://localhost:2222/api/marker?icon=${encodeURIComponent(bookmark.icon)}`}
          alt={bookmark.label ?? bookmark.type}
          className="w-full h-full object-contain"
          draggable={false}
          onError={() => setFailed(true)}
        />
      </span>
    );
  }

  return (
    <span
      className="text-[#25272e] w-[22px] h-[22px] rounded-full flex items-center justify-center"
      style={{ backgroundColor: color }}
    >
      <Icon size={16} strokeWidth={2.5} />
    </span>
  );
}

export function MarkerStem({ bookmark, height }: { bookmark: Bookmark; height: number }) {
  return (
    <span
      className="block w-[2px]"
      style={{ height, backgroundColor: bookmark.color ?? DEFAULT_COLOR }}
    />
  );
}
