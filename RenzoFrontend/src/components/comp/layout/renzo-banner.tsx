import React from "react";

/** The Renzo Shiori mark (the app is dark-only, so only the light-on-dark artwork). */
export function RenzoBanner({ className = "" }: { className?: string }) {
  return (
    // eslint-disable-next-line @next/next/no-img-element
    <img
      src="/renzo-login-banner-dark.png?v=shiori"
      alt="Renzo Shiori"
      className={`block w-auto ${className}`}
      draggable={false}
    />
  );
}
