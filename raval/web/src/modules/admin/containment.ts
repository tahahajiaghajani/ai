/**
 * Privilege containment as far as a page can tell (the server decides, AdminGuard.DemandContains): an administrator
 * acts on another person's account (password, two-step sign-in, lock, sessions, status) only when that account holds
 * no global permission the administrator does not hold, and only a system administrator acts on a system
 * administrator's account. Used to hide buttons that the server would refuse.
 */
export function canActOn(
  viewer: { isSystemAdmin: boolean; permissions: string[] },
  target: { isSystemAdmin?: boolean; globalPermissions?: string[] },
): boolean {
  if (viewer.isSystemAdmin) return true;
  if (target.isSystemAdmin) return false;
  const mine = new Set(viewer.permissions);
  return (target.globalPermissions ?? []).every((p) => mine.has(p));
}
