-- The notifications' health check (DeliveryHealth) reads per channel the newest delivery that went and the failures
-- after it: their count up to a cap, the oldest and the newest one's error. Each is a short range of one channel's
-- entries here, not every delivery of the day sorted.
create index if not exists notification_deliveries_channel_idx
  on core.notification_deliveries (status, channel, updated_at desc, notification_id desc);
