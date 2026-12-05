// Submit / approve / reject: a dialog that asks for a comment and posts it with the version the person acted on.
import { Input, Modal, message } from "antd";
import { api, ApiError, errorMessage } from "@/app/api";

export interface CommentActionOptions {
  /** a reason is required (rejecting) */
  required?: boolean;
  /** the version the person looked at: the server refuses (409) when another one became current meanwhile */
  versionId?: string;
}

/**
 * Asks for a comment and posts `{ comment, versionId }`. A missing reason or a refused request keeps the dialog open
 * with a message and throws nothing: AntD's static confirm re-throws a rejected `onOk` as an unhandled rejection, so
 * `onOk` takes `close` and returns no promise. When the version changed meanwhile (409) the dialog closes and the page
 * refreshes, so the person sees the new version before deciding.
 */
export function commentAction(title: string, url: string, onDone: () => void, options: CommentActionOptions = {}) {
  let comment = "";
  let busy = false;
  const dialog = Modal.confirm({
    title,
    content: <Input.TextArea rows={3} placeholder={options.required ? "دلیل (لازم)" : "توضیح (اختیاری)"} onChange={(e) => (comment = e.target.value)} />,
    okText: "تأیید",
    cancelText: "انصراف",
    onOk: (close: () => void) => {
      if (busy) return;
      if (options.required && !comment.trim()) {
        void message.warning("دلیل را بنویسید");
        return;
      }
      busy = true;
      dialog.update({ okButtonProps: { loading: true } });
      api.post(url, { comment, versionId: options.versionId }).then(
        () => {
          close();
          onDone();
        },
        (e: unknown) => {
          busy = false;
          void message.error(errorMessage(e));
          if (e instanceof ApiError && e.status === 409) {
            close();
            onDone();
            return;
          }
          dialog.update({ okButtonProps: { loading: false } });
        },
      );
    },
  });
}
