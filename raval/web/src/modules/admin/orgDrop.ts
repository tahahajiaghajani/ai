/** What rc-tree hands onDrop (the parts the org chart reads). */
export interface TreeDropInfo {
  dragNode: { key: unknown };
  /** pos: the node's path of sibling indexes ("0-0-2") */
  node: { key: unknown; pos?: string };
  /** false when the unit was dropped onto the node itself, true between nodes */
  dropToGap: boolean;
  /** the node's index among its siblings plus -1/0/1: not "onto the node" by itself */
  dropPosition?: number;
}

/**
 * The move a drop in the org chart asks for: a unit dropped onto another unit goes under it (between units is not a
 * move). rc-tree's onDrop reports dropPosition as the node's index among its siblings plus the relative position, so
 * "onto the node" is dropToGap === false, not dropPosition === 0 (which held only for the first child of a parent).
 */
export function orgDropMove<T extends { id: string; parentId?: string | null }>(info: TreeDropInfo, byId: Map<string, T>): { drag: T; target: T } | null {
  if (info.dropToGap) return null;
  const drag = byId.get(info.dragNode.key as string);
  const target = byId.get(info.node.key as string);
  if (!drag || !target || drag.id === target.id || drag.parentId === target.id) return null;
  return { drag, target };
}
