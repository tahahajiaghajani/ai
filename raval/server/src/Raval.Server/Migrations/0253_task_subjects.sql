-- The people a step is about when its manager rule must not land on them (skipSubject: «اگر مدیر، خودِ همین شخص بود، به
-- مدیر بالاتر برسد»), kept with the task as its assignment found them. Neither an out-of-office delegation of whoever holds
-- the step nor a hand-over (forward, delegation of the task, reassignment, escalation, a queue it is sent to) lets one of
-- them hold it, claim it or act on it later (ProcessEngine.ActingFor, the kartable's ProcessQueries.ActorSql). Tasks made
-- before keep none.

alter table bpm.tasks add column if not exists subjects uuid[] not null default '{}';
