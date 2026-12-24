"use client";

import { useLayoutEffect, useSyncExternalStore } from "react";

/**
 * Runs before the first paint. «js» lets CSS hide what an effect is about to reveal; data-motion="off" (the
 * visitor's own choice, else the system's reduced-motion setting) keeps every effect still; data-intro marks the
 * first home-page view of a session, which opens with the logo being written.
 * Failsafe: if the app has not taken over (a failed chunk), «js» and the intro are taken away again and the page
 * reads as it does without JavaScript. It looks first after 3.5 s; while the page is still loading — a slow line
 * on a first visit — it keeps waiting, up to 15 s, and once everything has loaded it gives the app 2.5 s more.
 */
export const BOOT = `(function(){var d=document.documentElement;d.classList.add('js');var t0=Date.now(),done=0;function check(){if(d.classList.contains('fx-ready'))return;var now=Date.now();if(document.readyState==='complete'){if(!done)done=now;if(now-done<2500)return setTimeout(check,250)}else if(now-t0<15000)return setTimeout(check,500);d.classList.remove('js');d.removeAttribute('data-intro')}setTimeout(check,3500);try{var m=localStorage.getItem('sn-motion');if(m==='off'||(m!=='on'&&matchMedia('(prefers-reduced-motion: reduce)').matches))d.dataset.motion='off'}catch(e){}try{var p=location.pathname.replace(/\\/$/,'');if(d.dataset.motion!=='off'&&(p===''||p==='/en')&&!sessionStorage.getItem('sn-intro'))d.dataset.intro='1'}catch(e){}})();`;

const never = () => () => {};

/**
 * In server HTML the script runs as the page is parsed. A page React renders in the browser (the recovery shell
 * after an error, for one) never runs a <script> React creates, so there the same code is added once by hand.
 */
export function BootScript() {
  const fromServer = useSyncExternalStore(never, () => false, () => true);
  useLayoutEffect(() => {
    const h = document.documentElement;
    h.classList.add("fx-ready");
    if (h.classList.contains("js")) return;
    const s = document.createElement("script");
    s.textContent = BOOT;
    document.head.appendChild(s);
  }, []);
  return fromServer ? <script dangerouslySetInnerHTML={{ __html: BOOT }} /> : null;
}
