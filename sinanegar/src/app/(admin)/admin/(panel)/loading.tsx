/**
 * What the main column shows while a page of the panel is on its way (every page reads the database): the shell
 * stays where it is, and a thin streak runs along the rule under the place of the title.
 */
export default function PanelLoading() {
  return (
    <div className="ad-page">
      <div className="ad-loading" role="status">
        <span>در حال بازکردن صفحه…</span>
      </div>
    </div>
  );
}
