import { useState } from "react";
import { Link } from "react-router";
import { Alert, Button, Card, Empty, Form, List, Modal, Popconfirm, Select, Space, Spin, Tag, Tooltip, Typography, message } from "antd";
import { DisconnectOutlined, LinkOutlined, LockOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { errorMessage } from "@/app/api";
import { WithCode } from "@/components/forms/Bidi";
import { STATUS_LABELS } from "@/components/forms/schema";
import { faNum } from "@/lib/persian";
import { collabApi, collabKeys, LINK_KINDS, type LinkItem, type LinkKind } from "./api";
import { RecordPicker } from "./RecordPicker";

/**
 * The record's links to records of any forms, grouped by kind (the other end of a link made there shows the inverse kind).
 * A record the person cannot read is «رکورد محرمانه» — the server sends nothing else about it. A link is taken away only
 * where the server says it may be (`canRemove`): never one whose other end the person cannot read (every such link
 * alike), nor one whose other end is the record of a case about them.
 */
export function LinksPanel({ formId, recordId }: { formId: string; recordId: string }) {
  const qc = useQueryClient();
  const q = useQuery({ queryKey: collabKeys.links(recordId), queryFn: () => collabApi.links(formId, recordId) });
  const [adding, setAdding] = useState(false);
  const live = (q.data?.items ?? []).filter((l) => !l.removedAt);
  const groups = LINK_KINDS.map((k) => ({ ...k, items: live.filter((l) => l.kind === k.value) })).filter((g) => g.items.length > 0);
  const canEdit = !!q.data?.canEdit;

  const remove = async (l: LinkItem) => {
    try {
      await collabApi.removeLink(formId, recordId, l.id);
      message.success("پیوند برداشته شد.");
      await qc.invalidateQueries({ queryKey: collabKeys.links(recordId) });
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  return (
    <Card
      size="small"
      title={<Space><LinkOutlined />پیوندها{live.length > 0 && <Tag style={{ marginInlineEnd: 0 }}>{faNum(live.length)}</Tag>}</Space>}
      extra={canEdit && <Button size="small" icon={<PlusOutlined />} onClick={() => setAdding(true)}>افزودن پیوند</Button>}
    >
      {q.isLoading ? <Spin /> : q.error ? <Alert type="error" title={errorMessage(q.error)} /> : groups.length === 0 ? (
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="به رکورد دیگری پیوند ندارد" />
      ) : groups.map((g) => (
        <div key={g.value} style={{ marginBottom: 8 }}>
          <Typography.Text type="secondary">{g.label}</Typography.Text>
          <List
            size="small"
            dataSource={g.items}
            renderItem={(l) => (
              <List.Item
                actions={canEdit && l.canRemove ? [
                  <Popconfirm key="r" title="این پیوند برداشته شود؟" okText="بردار" cancelText="انصراف" onConfirm={() => remove(l)}>
                    <Tooltip title="برداشتن پیوند"><Button size="small" type="text" danger icon={<DisconnectOutlined />} /></Tooltip>
                  </Popconfirm>,
                ] : []}
              >
                <LinkedRecord link={l} />
              </List.Item>
            )}
          />
        </div>
      ))}
      <AddLink open={adding} formId={formId} recordId={recordId} onClose={() => setAdding(false)}
        onAdded={async () => { setAdding(false); await qc.invalidateQueries({ queryKey: collabKeys.links(recordId) }); }} />
    </Card>
  );
}

/** The other record of a link: a link to it when readable, otherwise only «رکورد محرمانه». */
export function LinkedRecord({ link }: { link: LinkItem }) {
  if (!link.record)
    return (
      <Tooltip title="رکوردی که اجازهٔ دیدن آن را ندارید">
        <Space size={4}><LockOutlined /><Typography.Text type="secondary">رکورد محرمانه</Typography.Text></Space>
      </Tooltip>
    );
  const r = link.record;
  const text = r.title || r.number || "رکورد بی‌عنوان";
  return (
    <Space wrap size={4}>
      <Link to={`/forms/${r.formId}/records/${r.id}`}><WithCode text={text} code={r.number} /></Link>
      {r.number && r.title && <Tag className="ltr" style={{ marginInlineEnd: 0 }}>{r.number}</Tag>}
      <span className="muted" style={{ fontSize: 12 }}>{r.formTitle}</span>
      {r.deleted ? <Tag color="red">حذف‌شده</Tag> : <Tag>{STATUS_LABELS[r.status] ?? r.status}</Tag>}
    </Space>
  );
}

function AddLink({ open, formId, recordId, onClose, onAdded }: { open: boolean; formId: string; recordId: string; onClose: () => void; onAdded: () => void }) {
  const [kind, setKind] = useState<LinkKind>("relates");
  const [target, setTarget] = useState<string>();
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string>();
  const save = async () => {
    if (!target) return;
    setSaving(true);
    setError(undefined);
    try {
      await collabApi.addLink(formId, recordId, kind, target);
      message.success("پیوند ثبت شد.");
      setTarget(undefined);
      onAdded();
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setSaving(false);
    }
  };
  return (
    <Modal open={open} title="پیوند به رکورد دیگر" okText="ثبت پیوند" cancelText="انصراف" onOk={save} okButtonProps={{ disabled: !target, loading: saving }}
      onCancel={() => { setError(undefined); setTarget(undefined); onClose(); }} destroyOnHidden>
      <Form layout="vertical">
        <Form.Item label="این رکورد…">
          <Select value={kind} onChange={setKind} options={LINK_KINDS.map((k) => ({ value: k.value, label: k.sentence }))} />
        </Form.Item>
        <Form.Item label="رکورد" extra="فقط رکوردهایی که اجازهٔ دیدنشان را دارید پیدا می‌شوند.">
          <RecordPicker value={target} onChange={setTarget} exclude={recordId} />
        </Form.Item>
      </Form>
      {error && <Alert type="error" title={error} />}
    </Modal>
  );
}
