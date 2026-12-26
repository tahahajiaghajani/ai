-- Outbox gaps (Modules/Automation/Services/Dispatcher.cs): auto.cursor.gap_xmax is now a transaction id the dispatcher
-- took after the snapshot that first saw the gap, and the gap is passed once a later snapshot's xmin is above it. It
-- used to be that snapshot's xmax, which a transaction still running can be above (it is then not listed in the
-- snapshot at all), so a gap recorded the old way is forgotten here: it is seen afresh and bounded the new way.
-- Dispatchers no longer lock the cursor row (an advisory lock keeps them one at a time). Owner: Modules/Automation.
update auto.cursor set gap_at = null, gap_xmax = null where gap_at is not null or gap_xmax is not null;

comment on column auto.cursor.gap_xmax is
  'transaction id taken by the dispatcher after the snapshot that first saw the gap at gap_at; the gap is passed once a snapshot''s xmin is above it';
