import { createElement, forwardRef } from 'react';
import type { LucideIcon, LucideIconNode, LucideProps } from 'lucide-react';
import { Icon, Bookmark, HeartHandshake, Skull, Swords, Castle } from 'lucide-react';
import { crosshair2Dot } from '@lucide/lab';
import { BookmarkType } from '../Models/types';

// Removed from @lucide/lab in 0.19
const soccerBall: LucideIconNode[] = [
  ['circle', { cx: '12', cy: '12', r: '10', key: '1mglay' }],
  [
    'path',
    {
      d: 'M11.9 6.7s-3 1.3-5 3.6c0 0 0 3.6 1.9 5.9 0 0 3.1.7 6.2 0 0 0 1.9-2.3 1.9-5.9 0 .1-2-2.3-5-3.6',
      key: '1mg18b',
    },
  ],
  ['path', { d: 'M11.9 6.7V2', key: '1t12cm' }],
  ['path', { d: 'M16.9 10.4s3-1.4 4.5-1.6', key: '8aq2q9' }],
  ['path', { d: 'M15 16.3s1.9 2.7 2.9 3.7', key: 'volqrc' }],
  ['path', { d: 'M8.8 16.3S6.9 19 6 20', key: '1atvv1' }],
  ['path', { d: 'M2.6 8.7C4 9 7 10.4 7 10.4', key: '1uixp3' }],
];

export const Crosshair2Dot = forwardRef<SVGSVGElement, LucideProps>((props, ref) =>
  createElement(Icon, { ...props, ref, iconNode: crosshair2Dot }),
) as LucideIcon;

const SoccerBall = forwardRef<SVGSVGElement, LucideProps>((props, ref) =>
  createElement(Icon, { ...props, ref, iconNode: soccerBall }),
) as LucideIcon;

const DEFAULT_ICON_MAPPING: Record<BookmarkType, LucideIcon> = {
  Manual: Bookmark,
  Kill: Crosshair2Dot,
  Goal: SoccerBall,
  Assist: HeartHandshake,
  Death: Skull,
  Objective: Castle,
};

const GAME_ICON_OVERRIDES: Record<number, Partial<Record<BookmarkType, LucideIcon>>> = {
  115: { Kill: Swords }, // League of Legends
};

export function getIconMapping(igdbId?: number): Record<BookmarkType, LucideIcon> {
  if (igdbId && GAME_ICON_OVERRIDES[igdbId]) {
    return { ...DEFAULT_ICON_MAPPING, ...GAME_ICON_OVERRIDES[igdbId] };
  }
  return DEFAULT_ICON_MAPPING;
}
