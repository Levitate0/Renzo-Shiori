"use client";

import React from "react";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { CardFooter } from "@/components/ui/card";
import { ContentPreferencesSection } from "@/components/comp/settings-manager";
import { useContentPreferences, useUpdateContentPreferences } from "@/lib/api/hooks/useSettings";
import type { ContentPreferences } from "@/lib/api/types";

/**
 * The caller's own languages and content filters, on the Account page so every
 * user can reach them (they used to live only on the owner's Settings page,
 * review finding 116). The server stores only what changed.
 */
export function AccountContentPreferences() {
  const { data: server } = useContentPreferences();
  const update = useUpdateContentPreferences();
  const [prefs, setPrefs] = React.useState<ContentPreferences | null>(null);
  React.useEffect(() => {
    if (server) setPrefs(server);
  }, [server]);

  if (!prefs) return null;
  const dirty = JSON.stringify(prefs) !== JSON.stringify(server);

  const save = async () => {
    try {
      await update.mutateAsync(prefs);
      toast.success("Content preferences saved");
    } catch (e) {
      toast.error(e instanceof Error ? e.message : "Couldn't save content preferences");
    }
  };

  return (
    <>
      <ContentPreferencesSection
        localSettings={prefs}
        setLocalSettings={(u) => setPrefs((p) => (p ? u(p) : p))}
      />
      <CardFooter className="justify-end">
        <Button onClick={() => void save()} disabled={!dirty || update.isPending}>
          Save
        </Button>
      </CardFooter>
    </>
  );
}
