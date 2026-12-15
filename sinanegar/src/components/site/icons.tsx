import type { ReactNode } from "react";
import type { ChannelKey } from "@/lib/contact";

const svg = (children: ReactNode, fill = false) => (
  <svg viewBox="0 0 24 24" fill={fill ? "currentColor" : "none"} stroke={fill ? "none" : "currentColor"} strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    {children}
  </svg>
);

export const Arrow = () => (
  <svg className="arrow" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    <path d="M4 12h15M13 6l6 6-6 6" />
  </svg>
);
export const MenuIcon = () => svg(<path d="M3.5 7h17M3.5 12h17M3.5 17h11" />);
export const CloseIcon = () => svg(<path d="M5 5l14 14M19 5 5 19" />);
/** a reader: the door to «کتابخانۀ من» and to signing in */
export const ReaderIcon = () => svg(<><circle cx="12" cy="8" r="3.4" /><path d="M5 20c.6-3.6 3.4-5.6 7-5.6s6.400 2 7 5.600" /></>);
export const PlayIcon = () => svg(<path d="M8 5.500v13l11-6.500L8 5.500Z" />, true);
export const PauseIcon = () => svg(<path d="M7.500 5.500h3v13h-3zM13.500 5.500h3v13h-3z" />, true);
export const HeadphonesIcon = () => svg(<><path d="M4.500 14.500V12a7.500 7.500 0 0 1 15 0v2.500" /><rect x="3.500" y="13.500" width="4" height="6" rx="1.500" /><rect x="16.500" y="13.500" width="4" height="6" rx="1.500" /></>);
export const PageIcon = () => svg(<><path d="M7 3.500h7l4 4V20a.500.500 0 0 1-.500.500h-10.500a.500.500 0 0 1-.500-.500V4a.500.500 0 0 1 .500-.500Z" /><path d="M14 3.500V8h4M9.500 12.500h5M9.500 16h5" /></>);
export const LockIcon = () => svg(<><rect x="5.500" y="10.500" width="13" height="9.500" rx="1.500" /><path d="M8.500 10.500V8a3.500 3.500 0 0 1 7 0v2.500" /></>);
export const BasketIcon = () => svg(<><path d="M4 8.5h16l-1.4 10.2a1.5 1.5 0 0 1-1.5 1.3H6.9a1.5 1.5 0 0 1-1.5-1.3L4 8.5Z" /><path d="M8.5 8.5V7a3.5 3.5 0 0 1 7 0v1.5" /></>);

/** plain line drawings of each channel (not the vendors' trademarks) */
export const CHANNEL_ICONS: Record<ChannelKey, ReactNode> = {
  address: svg(<><path d="M12 21s-6.5-5.6-6.5-10.4A6.5 6.5 0 0 1 12 4a6.5 6.5 0 0 1 6.5 6.6C18.5 15.4 12 21 12 21Z" /><circle cx="12" cy="10.5" r="2.3" /></>),
  landline: svg(<path d="M6.5 4h3l1.2 4-2 1.3a11 11 0 0 0 6 6l1.3-2 4 1.2v3A2.5 2.5 0 0 1 17.5 20 13.5 13.5 0 0 1 4 6.500 2.5 2.5 0 0 1 6.5 4Z" />),
  mobile: svg(<><rect x="7" y="3" width="10" height="18" rx="2" /><path d="M11 17.5h2" /></>),
  email: svg(<><rect x="3" y="5.5" width="18" height="13" rx="1.5" /><path d="m3.5 7 8.5 6 8.5-6" /></>),
  instagram: svg(<><rect x="4" y="4" width="16" height="16" rx="4.5" /><circle cx="12" cy="12" r="3.6" /><circle cx="16.6" cy="7.4" r=".6" fill="currentColor" /></>),
  telegram: svg(<path d="M20.5 4.5 3.5 11l5 2 2 6 3-4 4.5 3.5 2.5-14ZM8.5 13l8-5.500-6 7" />),
  bale: svg(<><path d="M12 3.5a8.500 8.500 0 0 1 0 17H4.500l1.800-3A8.500 8.500 0 0 1 12 3.5Z" /><path d="m8.5 12 2.500 2.500 4.500-5" /></>),
  whatsapp: svg(<><path d="M12 3.5a8.5 8.5 0 0 0-7.300 12.900L3.500 20.500l4.300-1.100A8.500 8.500 0 1 0 12 3.5Z" /><path d="M9 8.500c-.500 3 3.500 7 6.500 6.500l.800-1.500-2-1-1 1c-1-.300-2.300-1.600-2.600-2.600l1-1-1-2L9 8.500Z" /></>),
  hours: svg(<><circle cx="12" cy="12" r="8.5" /><path d="M12 7.500V12l3 2" /></>),
};
