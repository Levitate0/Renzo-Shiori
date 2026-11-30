import React from "react";

/** The Renzo Shiori mark (the app is dark-only, so only the light-on-dark artwork). */
export function RenzoLogo({ className = "" }: { className?: string }) {
  return (
    // eslint-disable-next-line @next/next/no-img-element
    <img
      src="/renzo-logo-dark.png"
      alt="Renzo Shiori"
      className={`block ${className}`}
      draggable={false}
    />
  );
}
