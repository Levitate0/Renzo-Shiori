"use client";

import { useSearchParams, useRouter } from "next/navigation";
import { useState, useEffect, useMemo, useRef, Suspense } from "react";
import { useSeriesById, useDeleteSeries, useUpdateSeries, useVerifyIntegrity, useCleanupSeries, useRefreshSeries, useScanSeries } from "@/lib/api/hooks/useSeries";
import { parseAutoBuyPref } from "@/lib/utils/autobuy-prefs";
import { useAuth } from "@/contexts/auth-context";
import { parsePriorityPrefs } from "@/lib/utils/priority-prefs";
import { useToast } from "@/hooks/use-toast";
import { seriesService } from "@/lib/api/services/seriesService";
import { useQueryClient } from '@tanstack/react-query';
import { Button } from "@/components/ui/button";
import { Switch } from "@/components/ui/switch";
import { Label } from "@/components/ui/label";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Trash2, ShieldCheck } from "lucide-react";
import { SeriesStatus, ArchiveResult, type ExistingSource, type SeriesExtendedInfo, type SeriesIntegrityResult } from "@/lib/api/types";
import { useSeriesContext } from "@/contexts/series-context";

import { usePermission } from "@/hooks/use-permission";

import { DownloadsPanel } from "@/components/comp/series/detail/downloads-panel";
import { SeriesHero } from "@/components/comp/series/detail/series-hero";
import { SourcesSection } from "@/components/comp/series/detail/sources-section";
import { ChaptersSection } from "@/components/comp/series/detail/chapters-section";
import { SeriesRibbon } from "@/components/comp/series/detail/series-ribbon";



export default function SeriesPage() {
  return (
    <Suspense fallback={<div className="flex items-center justify-center h-64">Loading...</div>}>
      <SeriesPageContent />
    </Suspense>
  );
}

function SeriesPageContent() {
  const searchParams = useSearchParams();
  const router = useRouter();
  const seriesId = searchParams.get('id');
  const { setSeriesTitle } = useSeriesContext();
  const queryClient = useQueryClient();

  // Permissions
  const canEdit = usePermission('canEditSeries');
  const canDelete = usePermission('canDeleteSeries');
  const canManageDownloads = usePermission('canManageDownloads');

  // Track deletion state to prevent loops
  const [isDeleting, setIsDeleting] = useState(false);

  const { data: series, isLoading, error, refetch } = useSeriesById(seriesId || '', !isDeleting);
  const { user } = useAuth();
  const deleteSeries = useDeleteSeries();
  const updateSeriesMutation = useUpdateSeries();
  const verifyIntegrity = useVerifyIntegrity();
  const cleanupSeries = useCleanupSeries();
  const refreshSeries = useRefreshSeries();
  const scanSeries = useScanSeries();
  const { toast } = useToast();
  
  // Provider switch state management
  const [providerSwitches, setProviderSwitches] = useState<Record<string, { useTitle: boolean; useCover: boolean; useStorage: boolean; useStatus: boolean }>>({});
  // Id of the series whose providers have been seeded into the local switch
  // state. A ref, not derived from the state itself: "the state is empty" is
  // indistinguishable from "this series has no sources", and conflating the two
  // is what looped the seeding effect forever.
  const seededSeriesRef = useRef<string | null>(null);

  // Provider priority order — a local buffer of provider IDs, highest priority
  // first. Reordering (click, drag, or Revert to Default) only ever edits this
  // array; nothing is sent to the server until the Apply button is pressed
  // (see handleApplyProviderOrder), so a full drag-through-the-list reorder is
  // one save, not one save per step.
  const [providerOrder, setProviderOrder] = useState<string[] | null>(null);

  // Provider disabled state management  
  const [providerDisabledStates, setProviderDisabledStates] = useState<Record<string, boolean>>({});  // Provider deleted state management  
  const [providerDeletedStates, setProviderDeletedStates] = useState<Record<string, boolean>>({});

  // Pause downloads state management
  const [pausedDownloads, setPausedDownloads] = useState<boolean>(false);  // Provider fromChapter state management
  const [providerFromChapters, setProviderFromChapters] = useState<Record<string, string>>({});
  // Bumped to re-seed the local copies from the server's series (see saveFailed).
  const [reseedNonce, setReseedNonce] = useState(0);

  // A failed save must not leave its change on screen. The cached series is
  // only replaced on success, so re-seed from it now, and refetch in case the
  // server applied the save anyway (a timeout, say).
  const saveFailed = (error: unknown) => {
    console.error('Failed to save series:', error);
    seededSeriesRef.current = null;
    setProviderDeletedStates({});
    setReseedNonce((n) => n + 1);
    void refetch();
    toast({ variant: "destructive", title: "Couldn't save the series", description: error instanceof Error ? error.message : undefined });
  };

  // Delete dialog state management
  const [showDeleteDialog, setShowDeleteDialog] = useState(false);
  const [deletePhysicalFiles, setDeletePhysicalFiles] = useState(false);
  
  // Verify integrity dialog state management
  const [showVerifyDialog, setShowVerifyDialog] = useState(false);
  const [verifyResult, setVerifyResult] = useState<SeriesIntegrityResult | null>(null);
  const [showCleanupDialog, setShowCleanupDialog] = useState(false);
  
  // Track user activity for periodic refresh logic
  const lastActivityRef = useRef<number>(Date.now());
  const lastSeriesDataRef = useRef<SeriesExtendedInfo | null>(null);
  
  // Track user activity (mouse, keyboard, touch events)
  useEffect(() => {
    const updateActivity = () => {
      lastActivityRef.current = Date.now();
    };

    const events = ['mousedown', 'keypress', 'scroll', 'touchstart', 'click'];
    
    events.forEach(event => {
      document.addEventListener(event, updateActivity, true);
    });

    return () => {
      events.forEach(event => {
        document.removeEventListener(event, updateActivity, true);
      });
    };
  }, []);

  // Periodic refresh of series data when user is idle
  useEffect(() => {
    if (!seriesId || isDeleting) return;

    const interval = setInterval(async () => {
      const now = Date.now();
      const timeSinceLastActivity = now - lastActivityRef.current;
      const oneMinuteInMs = 60 * 1000;
      
      // Only refresh if user has been idle for at least 1 minute
      if (timeSinceLastActivity < oneMinuteInMs) return;

      try {
        // Get fresh data from server
        const freshSeriesData = await seriesService.getSeriesById(seriesId);
        
        // Compare with previous data using memo-like logic
        const hasChanges = !lastSeriesDataRef.current || 
          JSON.stringify(lastSeriesDataRef.current) !== JSON.stringify(freshSeriesData);

        if (hasChanges) {
          // Update the query cache with fresh data
          queryClient.setQueryData(['series', 'detail', seriesId], freshSeriesData);
          
          // Store the new data for next comparison
          lastSeriesDataRef.current = freshSeriesData;
          
          console.log('Series data refreshed due to changes detected (user idle)');
        }
      } catch (error) {
        console.error('Failed to refresh series data:', error);
      }
    }, 60000); // Check every 60 seconds

    return () => clearInterval(interval);
  }, [seriesId, isDeleting, queryClient]);

  // Store series data for comparison on each update
  useEffect(() => {
    if (series && !isDeleting) {
      lastSeriesDataRef.current = series;
    }
  }, [series, isDeleting]);
  
  // Helper function that allows updating with an explicit pausedDownloads value
  // (and optionally an explicit manual-18+ value; ...series carries it otherwise)
  const updateSeriesWithPausedDownloads = async (overridePausedDownloads: boolean, overrideNsfw?: boolean, overrideHideDecimal?: boolean, overridePrioritizeFree?: boolean) => {
    if (!series || isDeleting) return;

    try {
      // Create updated series object with current state
      const updatedSeries = {
        ...series,
        pausedDownloads: overridePausedDownloads,
        nsfw: overrideNsfw ?? series.nsfw ?? false,
        hideDecimalChapters: overrideHideDecimal ?? series.hideDecimalChapters ?? false,
        prioritizeFreeChapters: overridePrioritizeFree ?? series.prioritizeFreeChapters ?? false,
        providers: series.providers.map(provider => {
          const switches = providerSwitches[provider.id];
          const fromChapterValue = providerFromChapters[provider.id];
          
          const updatedProvider = {
            ...provider,
            isDisabled: provider.isUninstalled ? true : (providerDisabledStates[provider.id] ?? provider.isDisabled),
            isDeleted: providerDeletedStates[provider.id] ?? false,
            fromChapter: fromChapterValue !== undefined ? parseFloat(fromChapterValue || "0") : provider.fromChapter,
            useTitle: switches?.useTitle ?? provider.useTitle,
            useCover: switches?.useCover ?? provider.useCover,
            isStorage: switches?.useStorage ?? provider.isStorage,
            useStatus: switches?.useStatus ?? provider.useStatus,
          };
          return updatedProvider;
        })
      };

      // Check if any provider is deleted
      const hasDeletedProviders = updatedSeries.providers.some(p => p.isDeleted);

      // Call backend update using the mutation hook
      const result = await updateSeriesMutation.mutateAsync(updatedSeries);

      // Update local state with the response from backend
      // This ensures that if the backend changed any values (like fromChapter), the UI reflects them
      if (result && result.providers) {
        const updatedFromChapters: Record<string, string> = {};
        const updatedDisabledStates: Record<string, boolean> = {};
        
        result.providers.forEach(provider => {
          updatedFromChapters[provider.id] = provider.fromChapter?.toString() || "";
          // Update disabled states with backend response
          updatedDisabledStates[provider.id] = provider.isUninstalled ? true : (provider.isDisabled ?? false);
        });
        
        
        // Update the fromChapter state with values from backend response
        setProviderFromChapters(updatedFromChapters);
        
        // Update the disabled states with values from backend response
        setProviderDisabledStates(prev => ({
          ...prev,
          ...updatedDisabledStates
        }));
        
        // Also update pausedDownloads in case it was changed by backend
        setPausedDownloads(result.pausedDownloads ?? false);
      }

      // Use optimistic update instead of invalidation to prevent unnecessary refetching
      // Update the React Query cache directly with the result from the backend
      if (result) {
        queryClient.setQueryData(['series', 'detail', series.id], result);
      }
      
      // Library invalidation is now handled by the useUpdateSeries hook automatically
      
      // Only invalidate if provider count actually changed (to handle edge cases)
      const providerCountChanged = result && result.providers.length !== series.providers.length;
      if (providerCountChanged) {
        await queryClient.invalidateQueries({ 
          queryKey: ['series', 'detail', series.id] 
        });
      }
    } catch (error) {
      saveFailed(error);
    }
  };

  // Standard update series function (uses current pausedDownloads state)
  const updateSeries = async () => {
    // Call the override function with the current pausedDownloads value
    await updateSeriesWithPausedDownloads(pausedDownloads);
  };

  // Generic update function that accepts explicit switch values
  const updateSeriesWithSwitches = async (providerId: string, newSwitches: { useTitle?: boolean; useCover?: boolean; useStorage?: boolean; useStatus?: boolean }) => {
    if (!series || isDeleting) return;
    
    try {
      // Create a temporary modified switches object with the new values
      const effectiveSwitches = {
        ...providerSwitches,
        [providerId]: {
          ...providerSwitches[providerId],
          ...newSwitches
        }
      };
      
      // Create updated series object with current state
      const updatedSeries = {
        ...series,
        pausedDownloads: pausedDownloads,
        providers: series.providers.map(provider => {
          // Use the modified switches for the specific provider
          const currentSwitches = provider.id === providerId ? 
            effectiveSwitches[providerId] : 
            (providerSwitches[provider.id] || { useTitle: false, useCover: false, useStorage: false, useStatus: false });
          const fromChapterValue = providerFromChapters[provider.id];
          
          const updatedProvider = {
            ...provider,
            isDisabled: provider.isUninstalled ? true : (providerDisabledStates[provider.id] ?? provider.isDisabled),
            isDeleted: providerDeletedStates[provider.id] ?? false,
            fromChapter: fromChapterValue !== undefined ? parseFloat(fromChapterValue || "0") : provider.fromChapter,
            useTitle: currentSwitches?.useTitle ?? provider.useTitle,
            useCover: currentSwitches?.useCover ?? provider.useCover,
            isStorage: currentSwitches?.useStorage ?? provider.isStorage,
            useStatus: currentSwitches?.useStatus ?? provider.useStatus,
          };
          
          
          return updatedProvider;
        })
      };



      // Call backend update using the mutation hook
      const result = await updateSeriesMutation.mutateAsync(updatedSeries);

      // Update local state with the response from backend if needed
      if (result && result.providers) {
        const updatedFromChapters: Record<string, string> = {};
        const updatedDisabledStates: Record<string, boolean> = {};
        const updatedSwitches: Record<string, { useTitle: boolean; useCover: boolean; useStorage: boolean; useStatus: boolean }> = {};
        
        result.providers.forEach(provider => {
          updatedFromChapters[provider.id] = provider.fromChapter?.toString() || "";
          // Update disabled states with backend response
          updatedDisabledStates[provider.id] = provider.isUninstalled ? true : (provider.isDisabled ?? false);
          // Update switches with backend response
          updatedSwitches[provider.id] = {
            useTitle: provider.useTitle ?? false,
            useCover: provider.useCover ?? false,
            useStorage: provider.isStorage ?? false,
            useStatus: provider.useStatus ?? false
          };
        });
        
        // Update the fromChapter state with values from backend response
        setProviderFromChapters(updatedFromChapters);
        
        // Update the disabled states with values from backend response
        setProviderDisabledStates(prev => ({
          ...prev,
          ...updatedDisabledStates
        }));
        
        // Update the switches with values from backend response
        setProviderSwitches(prev => ({
          ...prev,
          ...updatedSwitches
        }));
        
        // Also update pausedDownloads in case it was changed by backend
        setPausedDownloads(result.pausedDownloads ?? false);
      }

      // Use optimistic update instead of invalidation
      if (result) {
        queryClient.setQueryData(['series', 'detail', series.id], result);
      }
      
      // Always invalidate library cache when series data changes (for tab filtering)
      await queryClient.invalidateQueries({ 
        queryKey: ['series', 'library'] 
      });
      
      // Only refetch series data if provider count actually changed
      const hasDeletedProviders = updatedSeries.providers.some((p: any) => p.isDeleted);
      const providerCountChanged = result && result.providers.length !== series.providers.length;
      if (hasDeletedProviders && providerCountChanged) {
        await queryClient.invalidateQueries({ 
          queryKey: ['series', 'detail', series.id] 
        });
      }

    } catch (error) {
      saveFailed(error);
    }
  };

  // Effective priority order: the local buffer, reconciled against the
  // series' actual current sources (a source added/removed since the buffer
  // was seeded is appended/dropped) so it's always safe to render and apply.
  const effectiveProviderOrder = useMemo(() => {
    if (!series) return [] as string[];
    const known = new Set(series.providers.map(p => p.id));
    const base = (providerOrder ?? []).filter(id => known.has(id));
    const missing = series.providers
      .filter(p => !base.includes(p.id))
      .sort((a, b) => (a.priority ?? 0) - (b.priority ?? 0))
      .map(p => p.id);
    return [...base, ...missing];
  }, [series, providerOrder]);

  const providerOrderDirty = useMemo(() => {
    if (!series) return false;
    const serverOrder = [...series.providers]
      .sort((a, b) => (a.priority ?? 0) - (b.priority ?? 0))
      .map(p => p.id);
    return serverOrder.length !== effectiveProviderOrder.length
      || serverOrder.some((id, i) => id !== effectiveProviderOrder[i]);
  }, [series, effectiveProviderOrder]);

  // Reorder a source's per-series priority (0 = highest) — LOCAL ONLY, no save.
  // Swaps the moved source with its neighbour in the local buffer; nothing
  // reaches the server until Apply is pressed (handleApplyProviderOrder), so
  // a full reorder is one save instead of one save per step.
  const handleMoveProvider = (providerId: string, direction: 'up' | 'down') => {
    const idx = effectiveProviderOrder.indexOf(providerId);
    if (idx < 0) return;
    const swapIdx = direction === 'up' ? idx - 1 : idx + 1;
    if (swapIdx < 0 || swapIdx >= effectiveProviderOrder.length) return;
    const next = [...effectiveProviderOrder];
    [next[idx], next[swapIdx]] = [next[swapIdx]!, next[idx]!];
    setProviderOrder(next);
  };

  // Drag-and-drop reorder — same local-only buffer, given the full new order.
  const handleReorderProviders = (newOrder: string[]) => {
    setProviderOrder(newOrder);
  };

  // Reset the local buffer to match the current user's configured default
  // (Sources → "Default priority order", per-user), matching by provider
  // display name. Still local only — Apply must be pressed to save it.
  // No-ops (with a toast) if the user hasn't set one up.
  const handleRevertToDefault = () => {
    if (!series) return;
    const defaultOrder = parsePriorityPrefs(user?.preferences).defaultSourcePriorityOrder ?? [];
    if (defaultOrder.length === 0) {
      toast({
        title: "No default priority order set up",
        description: "Set one up on the Sources page's \"Default priority order\" tab first.",
      });
      return;
    }
    const rank = new Map(defaultOrder.map((name, i) => [name.toLowerCase(), i]));
    const next = [...series.providers]
      .map((p, originalIndex) => ({ p, originalIndex }))
      .sort((a, b) => {
        const ra = rank.get(a.p.provider.toLowerCase()) ?? Number.MAX_SAFE_INTEGER;
        const rb = rank.get(b.p.provider.toLowerCase()) ?? Number.MAX_SAFE_INTEGER;
        return ra !== rb ? ra - rb : a.originalIndex - b.originalIndex;
      })
      .map(({ p }) => p.id);
    setProviderOrder(next);
  };

  // Persist the local priority buffer — the ONLY point this reorder feature
  // talks to the API, regardless of how many local moves/drags led here.
  const handleApplyProviderOrder = async () => {
    if (!series || isDeleting) return;
    const priorityById: Record<string, number> = {};
    effectiveProviderOrder.forEach((id, i) => { priorityById[id] = i; });

    try {
      const updatedSeries = {
        ...series,
        pausedDownloads,
        providers: series.providers.map(provider => {
          const switches = providerSwitches[provider.id] || { useTitle: false, useCover: false, useStorage: false, useStatus: false };
          const fromChapterValue = providerFromChapters[provider.id];
          return {
            ...provider,
            isDisabled: provider.isUninstalled ? true : (providerDisabledStates[provider.id] ?? provider.isDisabled),
            isDeleted: providerDeletedStates[provider.id] ?? false,
            fromChapter: fromChapterValue !== undefined ? parseFloat(fromChapterValue || "0") : provider.fromChapter,
            useTitle: switches?.useTitle ?? provider.useTitle,
            useCover: switches?.useCover ?? provider.useCover,
            isStorage: switches?.useStorage ?? provider.isStorage,
            useStatus: switches?.useStatus ?? provider.useStatus,
            priority: priorityById[provider.id] ?? provider.priority,
          };
        }),
      };
      const result = await updateSeriesMutation.mutateAsync(updatedSeries);
      if (result) {
        queryClient.setQueryData(['series', 'detail', series.id], result);
        setProviderOrder(
          [...result.providers]
            .sort((a: { priority?: number }, b: { priority?: number }) => (a.priority ?? 0) - (b.priority ?? 0))
            .map((p: { id: string }) => p.id),
        );
      }
      toast({ title: "Source priority order saved" });
    } catch (error) {
      console.error('Failed to apply source priority order:', error);
      toast({ variant: "destructive", title: "Apply failed", description: "Could not update source priority." });
    }
  };

  // Helper function to update with explicit disabled state
  const updateSeriesWithDisabledState = async (providerId: string, disabledState: boolean) => {
    if (!series || isDeleting) return;
    
    try {
      // Create a temporary modified disabled states object with the new value
      const effectiveDisabledStates = {
        ...providerDisabledStates,
        [providerId]: disabledState
      };
      
      
      // Create updated series object with current state
      const updatedSeries = {
        ...series,
        pausedDownloads: pausedDownloads,
        providers: series.providers.map(provider => {
          const switches = providerSwitches[provider.id];
          const fromChapterValue = providerFromChapters[provider.id];
          // Use the modified disabled state for the specific provider
          const currentDisabledState = provider.id === providerId ? 
            disabledState : 
            (providerDisabledStates[provider.id] ?? provider.isDisabled);
          
          const updatedProvider = {
            ...provider,
            isDisabled: provider.isUninstalled ? true : currentDisabledState,
            isDeleted: providerDeletedStates[provider.id] ?? false,
            fromChapter: fromChapterValue !== undefined ? parseFloat(fromChapterValue || "0") : provider.fromChapter,
            useTitle: switches?.useTitle ?? provider.useTitle,
            useCover: switches?.useCover ?? provider.useCover,
            isStorage: switches?.useStorage ?? provider.isStorage,
            useStatus: switches?.useStatus ?? provider.useStatus,
          };
          
          
          return updatedProvider;
        })
      };


      // Call backend update using the mutation hook
      const result = await updateSeriesMutation.mutateAsync(updatedSeries);

      // Update local state with the response from backend if needed
      if (result && result.providers) {
        const updatedFromChapters: Record<string, string> = {};
        const updatedDisabledStates: Record<string, boolean> = {};
        
        result.providers.forEach(provider => {
          updatedFromChapters[provider.id] = provider.fromChapter?.toString() || "";
          // Update disabled states with backend response
          updatedDisabledStates[provider.id] = provider.isUninstalled ? true : (provider.isDisabled ?? false);
        });
        
        // Update the fromChapter state with values from backend response
        setProviderFromChapters(updatedFromChapters);
        
        // Update the disabled states with values from backend response
        setProviderDisabledStates(prev => ({
          ...prev,
          ...updatedDisabledStates
        }));
        
        // Also update pausedDownloads in case it was changed by backend
        setPausedDownloads(result.pausedDownloads ?? false);
      }

      // Use optimistic update instead of invalidation
      if (result) {
        queryClient.setQueryData(['series', 'detail', series.id], result);
      }
      
      // Always invalidate library cache when series data changes (for tab filtering)
      await queryClient.invalidateQueries({ 
        queryKey: ['series', 'library'] 
      });
      
      // Only refetch series data if provider count actually changed
      const hasDeletedProviders = updatedSeries.providers.some((p: any) => p.isDeleted);
      const providerCountChanged = result && result.providers.length !== series.providers.length;
      if (hasDeletedProviders && providerCountChanged) {
        await queryClient.invalidateQueries({ 
          queryKey: ['series', 'detail', series.id] 
        });
      }

    } catch (error) {
      saveFailed(error);
    }
  };

  // Helper function to update with explicit deleted state
  const updateSeriesWithDeletedState = async (providerId: string, deletedState: boolean) => {
    if (!series || isDeleting) return;
    
    try {
      // Create a temporary modified deleted states object with the new value
      const effectiveDeletedStates = {
        ...providerDeletedStates,
        [providerId]: deletedState
      };
      
      // Create updated series object with current state
      const updatedSeries = {
        ...series,
        pausedDownloads: pausedDownloads,
        providers: series.providers.map(provider => {
          const switches = providerSwitches[provider.id];
          const fromChapterValue = providerFromChapters[provider.id];
          // Use the modified deleted state for the specific provider
          const currentDeletedState = provider.id === providerId ? 
            deletedState : 
            (providerDeletedStates[provider.id] ?? false);
          
          const updatedProvider = {
            ...provider,
            isDisabled: provider.isUninstalled ? true : (providerDisabledStates[provider.id] ?? provider.isDisabled),
            isDeleted: currentDeletedState,
            fromChapter: fromChapterValue !== undefined ? parseFloat(fromChapterValue || "0") : provider.fromChapter,
            useTitle: switches?.useTitle ?? provider.useTitle,
            useCover: switches?.useCover ?? provider.useCover,
            isStorage: switches?.useStorage ?? provider.isStorage,
            useStatus: switches?.useStatus ?? provider.useStatus,
          };
          
          return updatedProvider;
        })
      };


      // Call backend update using the mutation hook
      const result = await updateSeriesMutation.mutateAsync(updatedSeries);

      // Update local state with the response from backend if needed
      if (result && result.providers) {
        const updatedFromChapters: Record<string, string> = {};
        const updatedDisabledStates: Record<string, boolean> = {};
        const updatedDeletedStates: Record<string, boolean> = {};
        
        result.providers.forEach(provider => {
          updatedFromChapters[provider.id] = provider.fromChapter?.toString() || "";
          // Update disabled states with backend response
          updatedDisabledStates[provider.id] = provider.isUninstalled ? true : (provider.isDisabled ?? false);
          // Update deleted states with backend response
          updatedDeletedStates[provider.id] = provider.isDeleted ?? false;
        });
        
        // Update the fromChapter state with values from backend response
        setProviderFromChapters(updatedFromChapters);
        
        // Update the disabled states with values from backend response
        setProviderDisabledStates(prev => ({
          ...prev,
          ...updatedDisabledStates
        }));
        
        // Update the deleted states with values from backend response
        setProviderDeletedStates(prev => ({
          ...prev,
          ...updatedDeletedStates
        }));
        
        // Also update pausedDownloads in case it was changed by backend
        setPausedDownloads(result.pausedDownloads ?? false);
      }

      // Use optimistic update instead of invalidation
      if (result) {
        queryClient.setQueryData(['series', 'detail', series.id], result);
      }
      
      // Always invalidate library cache when series data changes (for tab filtering)
      await queryClient.invalidateQueries({ 
        queryKey: ['series', 'library'] 
      });
      
      // Only refetch series data if provider count actually changed
      const hasDeletedProviders = updatedSeries.providers.some((p: any) => p.isDeleted);
      const providerCountChanged = result && result.providers.length !== series.providers.length;
      if (hasDeletedProviders && providerCountChanged) {
        await queryClient.invalidateQueries({ 
          queryKey: ['series', 'detail', series.id] 
        });
      }

    } catch (error) {
      saveFailed(error);
    }
  };

  // Cleanup effect to handle component unmount during deletion
  useEffect(() => {
    return () => {
      // If component is unmounting and we're deleting, cancel any ongoing queries
      if (isDeleting && seriesId) {
        queryClient.cancelQueries({ queryKey: ['series', 'detail', seriesId] });
        queryClient.cancelQueries({ queryKey: ['downloads', 'series', seriesId] });
      }
    };
  }, [isDeleting, seriesId, queryClient]);

  // Update series title in context when data loads
  useEffect(() => {
    // Don't update title if we're deleting
    if (isDeleting) {
      return;
    }
    
    if (series?.title) {
      setSeriesTitle(series.title);
    } else if (!seriesId) {
      setSeriesTitle('Error');
    } else if (isLoading) {
      setSeriesTitle('Loading...');
    } else if (error || !series) {
      setSeriesTitle('Error');
    }
  }, [series, isLoading, error, seriesId, setSeriesTitle, isDeleting]);  // Initialize provider switches from the series data (only when local state is empty)
  useEffect(() => {
    // Don't initialize if we're deleting
    if (isDeleting) {
      return;
    }
    
    if (series && series.providers) {
      // Seed once per series, tracked by id.
      //
      // This used to ask "is the local state still empty?" and treat that as
      // "not seeded yet". For a series with NO sources the seeded state IS
      // empty, so the answer stayed "not seeded" forever — and because each pass
      // wrote fresh object/array identities into state that the effect depends
      // on, it re-ran immediately and looped without end. That is React error
      // #185 (maximum update depth), which takes the whole page down as a
      // client-side exception, and it could only ever happen to a sourceless
      // series: one with providers seeds a non-empty map and settles on the
      // second pass.
      // Re-seeded whenever the SERVER's flags change (not on every refetch,
      // which would wipe a half-typed cutoff), and never mid-save. Seeding
      // once per id kept a copy from when the page opened, and the next
      // unrelated save sent it back: a source a migration had just disabled
      // came back on (review finding 94).
      const seedKey = series.id + "|" + JSON.stringify([
        series.pausedDownloads,
        series.providers.map((p) => [p.id, p.useTitle, p.useCover, p.isStorage, p.useStatus, p.isDisabled, p.isUninstalled, p.fromChapter, p.priority]),
      ]);
      if (seededSeriesRef.current !== seedKey && !updateSeriesMutation.isPending) {
        seededSeriesRef.current = seedKey;
        const initialSwitches: Record<string, { useTitle: boolean; useCover: boolean; useStorage: boolean; useStatus: boolean }> = {};
        const initialDisabledStates: Record<string, boolean> = {};
        const initialFromChapters: Record<string, string> = {};
        
        series.providers.forEach(provider => {
          const hasUnknownThumbnail = provider.thumbnailUrl?.toLowerCase().includes('unknown') ?? false;
          initialSwitches[provider.id] = {
            useTitle: provider.useTitle ?? false,
            useCover: hasUnknownThumbnail ? false : (provider.useCover ?? false),
            useStorage: provider.isStorage ?? false,
            useStatus: provider.useStatus ?? false
          };
          // If provider is uninstalled, it should be treated as disabled
          initialDisabledStates[provider.id] = provider.isUninstalled ? true : (provider.isDisabled ?? false);
          initialFromChapters[provider.id] = provider.fromChapter?.toString() || "";
        });

        setProviderSwitches(initialSwitches);
        setProviderDisabledStates(initialDisabledStates);
        setProviderFromChapters(initialFromChapters);
        setPausedDownloads(series.pausedDownloads ?? false);
        setProviderOrder(
          [...series.providers]
            .sort((a, b) => (a.priority ?? 0) - (b.priority ?? 0))
            .map((p) => p.id),
        );
      }
    }
    // providerSwitches is deliberately NOT a dependency: this effect writes it,
    // and reading it back here is what made the write re-trigger the effect.
  }, [series, isDeleting, updateSeriesMutation.isPending, reseedNonce]);
  // Compute derived values (only when series is available)
  const activeProviderForTitle = series?.providers.find(p =>
    !providerDeletedStates[p.id] && providerSwitches[p.id]?.useTitle
  );
  const activeProviderForCover = series?.providers.find(p =>
    !providerDeletedStates[p.id] && providerSwitches[p.id]?.useCover
  );// Check if all providers are disabled (including UI state changes, excluding unknown, uninstalled, and deleted providers)
  const knownProviders = series?.providers?.filter(provider =>
    !provider.isUnknown &&
    !provider.isUninstalled &&
    !providerDeletedStates[provider.id]
  ) || [];
  const allProvidersDisabled = knownProviders.length > 0 && knownProviders.every(provider => {
    const isDisabled = providerDisabledStates[provider.id] ?? provider.isDisabled;
    return isDisabled;
  });
  // Determine the display title and thumbnail based on active providers
  const displayTitle = activeProviderForTitle?.title || series?.title || '';
  const displayThumbnail = activeProviderForCover?.thumbnailUrl || series?.thumbnailUrl;
  
  // Calculate effective isActive state based on current provider states
  // A series is considered active if it has at least one enabled, known provider
  const hasActiveProviders = knownProviders.some(provider => {
    const isDisabled = providerDisabledStates[provider.id] ?? provider.isDisabled;
    return !isDisabled;
  });
  
  // Determine the effective series status
  const effectiveStatus = series && (!hasActiveProviders || allProvidersDisabled) ? SeriesStatus.DISABLED : (series?.status ?? SeriesStatus.UNKNOWN);

  // Update series title in context when display title changes
  useEffect(() => {
    // Don't update title if we're deleting
    if (isDeleting) {
      return;
    }
    
    if (displayTitle) {
      setSeriesTitle(displayTitle);
    }
  }, [displayTitle, setSeriesTitle, isDeleting]);

  // Handler for use title changes - enforce exclusivity
  const handleUseTitleChange = async (providerId: string, enabled: boolean) => {
    // Build the complete new state for all providers
    const allUpdates: Record<string, { useTitle?: boolean }> = {};
    
    if (enabled) {
      // Turn off useTitle for all other providers
      Object.keys(providerSwitches).forEach(id => {
        if (id !== providerId) {
          allUpdates[id] = { useTitle: false };
        }
      });
    }
    
    // Set the requested provider's useTitle
    allUpdates[providerId] = { useTitle: enabled };

    // Update state for all affected providers
    setProviderSwitches(prev => {
      const newSwitches = { ...prev };

      Object.keys(allUpdates).forEach(id => {
        if (newSwitches[id]) {
          newSwitches[id] = {
            ...newSwitches[id],
            ...allUpdates[id]
          };
        }
      });

      return newSwitches;
    });

    // Send a single update with all changes using the new values directly
    await updateSeriesWithCompleteState(allUpdates);
  };
  // Handler for use cover changes - enforce exclusivity
  const handleUseCoverChange = async (providerId: string, enabled: boolean) => {
    // Build the complete new state for all providers
    const allUpdates: Record<string, { useCover?: boolean }> = {};
    
    if (enabled) {
      // Turn off useCover for all other providers
      Object.keys(providerSwitches).forEach(id => {
        if (id !== providerId) {
          allUpdates[id] = { useCover: false };
        }
      });
    }
    
    // Set the requested provider's useCover
    allUpdates[providerId] = { useCover: enabled };

    // Update state for all affected providers
    setProviderSwitches(prev => {
      const newSwitches = { ...prev };

      Object.keys(allUpdates).forEach(id => {
        if (newSwitches[id]) {
          newSwitches[id] = {
            ...newSwitches[id],
            ...allUpdates[id]
          };
        }
      });

      return newSwitches;
    });

    // Send a single update with all changes using the new values directly
    await updateSeriesWithCompleteState(allUpdates);
  };  // Handler for use storage changes
  const handleUseStorageChange = async (providerId: string, enabled: boolean) => {
    // Build the update for this provider
    const switchUpdate = { [providerId]: { useStorage: enabled } };

    // Update state
    setProviderSwitches(prev => {
      const newSwitches = { ...prev };
      if (newSwitches[providerId]) {
        newSwitches[providerId] = {
          ...newSwitches[providerId],
          useStorage: enabled
        };
      }
      return newSwitches;
    });

    // Send update with the new value directly
    await updateSeriesWithCompleteState(switchUpdate);
  };

  // Handler for use-status changes — single-select, mirrors cover/title. The
  // chosen provider becomes the authority for the series' release status.
  const handleUseStatusChange = async (providerId: string, enabled: boolean) => {
    const allUpdates: Record<string, { useStatus?: boolean }> = {};
    if (enabled) {
      Object.keys(providerSwitches).forEach(id => {
        if (id !== providerId) allUpdates[id] = { useStatus: false };
      });
    }
    allUpdates[providerId] = { useStatus: enabled };

    setProviderSwitches(prev => {
      const newSwitches = { ...prev };
      Object.keys(allUpdates).forEach(id => {
        if (newSwitches[id]) newSwitches[id] = { ...newSwitches[id], ...allUpdates[id] };
      });
      return newSwitches;
    });

    await updateSeriesWithCompleteState(allUpdates);
  };  // Handler for provider disabled state changes
  const handleDisabledChange = (providerId: string, disabled: boolean) => {    setProviderDisabledStates(prev => ({
      ...prev,
      [providerId]: disabled
    }));

    // Trigger immediate update with explicit disabled state
    updateSeriesWithDisabledState(providerId, disabled);
  };  // Handler for provider deletion
  const handleDeleteProvider = (providerId: string) => {
    setProviderDeletedStates(prev => ({
      ...prev,
      [providerId]: true
    }));    // Also set the provider as disabled
    setProviderDisabledStates(prev => ({
      ...prev,
      [providerId]: true
    }));

    // Trigger immediate update with explicit deleted state
    updateSeriesWithDeletedState(providerId, true);  };
  // Handler for fromChapter changes
  const handleFromChapterChange = (providerId: string, value: string) => {
    
    // Create the updated fromChapters object
    const updatedFromChapters = {
      ...providerFromChapters,
      [providerId]: value
    };
    
    // Update state
    setProviderFromChapters(updatedFromChapters);
    
    // We need to modify the updateSeries function to handle explicit fromChapter values
    updateSeriesWithFromChapter(providerId, value);
  };  // Handler for pause downloads toggle
  const handlePausedDownloadsToggle = () => {
    // Calculate new value
    const newPausedDownloadsValue = !pausedDownloads;
    
    // Update state
    setPausedDownloads(newPausedDownloadsValue);
    
    // We need to modify the updateSeries function to handle explicit pausedDownloads value
    updateSeriesWithPausedDownloads(newPausedDownloadsValue);
  };

  // Handler for the manual 18+ flag toggle
  const handleNsfwToggle = () => {
    void updateSeriesWithPausedDownloads(pausedDownloads, !(series?.nsfw ?? false));
  };

  const handleHideDecimalToggle = () => {
    void updateSeriesWithPausedDownloads(pausedDownloads, undefined, !(series?.hideDecimalChapters ?? false));
  };

  // Prefer a free copy from a lower-priority source over a paywalled one, and
  // come back for the preferred source's copy once it is free there too.
  const handlePrioritizeFreeToggle = () => {
    void updateSeriesWithPausedDownloads(
      pausedDownloads, undefined, undefined, !(series?.prioritizeFreeChapters ?? false));
  };

  // Auto-buy override for this series (null = follow the account setting).
  // Its own endpoint, not the series save, so it can't be reset by one.
  const handleSetAutoBuy = async (value: boolean | null) => {
    if (!seriesId) return;
    try {
      await seriesService.setAutoBuy(seriesId, value);
      await refetch();
    } catch {
      toast({ variant: "destructive", title: "Couldn't change auto-buy for this series" });
    }
  };

  // Move the series into a different category folder (physical relocation).
  const handleSetCategory = async (category: string | null) => {
    if (!seriesId) return;
    try {
      const res = await seriesService.setCategory(seriesId, category);
      toast({
        title: res.moved ? "Series moved" : "Category updated",
        description: category
          ? `Now filed under ${category}.`
          : "Moved back to the library root.",
      });
      await queryClient.invalidateQueries({ queryKey: ['series', 'detail', seriesId] });
      await queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
      await refetch();
    } catch (e) {
      toast({
        title: "Couldn't change category",
        description: e instanceof Error ? e.message : "Please try again.",
        variant: "destructive",
      });
    }
  };

  // Handler for delete series button click
  const handleDeleteSeriesClick = () => {
    setShowDeleteDialog(true);
  };

  // Handler for delete series confirmation
  const handleDeleteSeriesConfirm = async () => {
    if (!seriesId) return;
    
    try {
      // Set deleting state to prevent further queries and polling
      setIsDeleting(true);
      
      // Cancel all ongoing queries for this series to prevent loops
      await queryClient.cancelQueries({ queryKey: ['series', 'detail', seriesId] });
      await queryClient.cancelQueries({ queryKey: ['downloads', 'series', seriesId] });
      
      await deleteSeries.mutateAsync({ 
        id: seriesId, 
        alsoPhysical: deletePhysicalFiles 
      });
      
      // Navigate back to library after successful deletion
      router.push('/library');
    } catch (error) {
      console.error('Failed to delete series:', error);
      toast({ variant: "destructive", title: "Couldn't delete the series", description: error instanceof Error ? error.message : undefined });
      // Reset deleting state on error so user can try again
      setIsDeleting(false);
    } finally {
      setShowDeleteDialog(false);
      setDeletePhysicalFiles(false); // Reset switch for next use
    }
  };

  // Handler for delete series cancellation
  const handleDeleteSeriesCancel = () => {
    setShowDeleteDialog(false);
    setDeletePhysicalFiles(false); // Reset switch for next use
  };

  // Handler for verify integrity button click
  const handleVerifyIntegrityClick = async () => {
    if (!seriesId) return;

    try {
      const result = await verifyIntegrity.mutateAsync(seriesId);
      setVerifyResult(result);

      // Re-fetch series data — verify may have recovered a truncated title
      await queryClient.invalidateQueries({ queryKey: ['series', 'detail', seriesId] });

      if (result.success) {
        // Show success dialog
        setShowVerifyDialog(true);
      } else {
        // Show cleanup dialog with problematic files
        setShowCleanupDialog(true);
      }
    } catch (error) {
      console.error('Failed to verify integrity:', error);
    }
  };

  // Handler for refresh metadata button click
  const handleRefreshClick = async () => {
    if (!seriesId) return;

    try {
      const result = await refreshSeries.mutateAsync(seriesId);
      toast({
        variant: "success",
        title: "Refresh queued",
        description: result.queued > 0
          ? `Checking ${result.queued} source${result.queued === 1 ? '' : 's'} for new metadata & chapters.`
          : "No active sources to refresh.",
      });
    } catch (error) {
      console.error('Failed to refresh series:', error);
      toast({
        variant: "destructive",
        title: "Refresh failed",
        description: "Could not queue the series refresh. Please try again.",
      });
    }
  };

  // Handler for the "Scan for new chapters" button click
  const handleScanClick = async () => {
    if (!seriesId) return;
    try {
      const result = await scanSeries.mutateAsync(seriesId);
      if (result.pruned > 0) {
        void queryClient.invalidateQueries({ queryKey: ['series', 'chapters', seriesId] });
      }
      const scanPart = result.queued > 0
        ? `Scanning ${result.queued} source${result.queued === 1 ? '' : 's'} for new chapters.`
        : "No active sources to scan.";
      const prunedPart = result.pruned > 0
        ? ` Removed ${result.pruned} stale chapter${result.pruned === 1 ? '' : 's'} from disabled sources.`
        : "";
      toast({
        variant: "success",
        title: "Scan queued",
        description: scanPart + prunedPart,
      });
    } catch (error) {
      console.error('Failed to scan series:', error);
      toast({
        variant: "destructive",
        title: "Scan failed",
        description: "Could not queue the chapter scan. Please try again.",
      });
    }
  };

  // Handler for verify success dialog close
  const handleVerifyDialogClose = async () => {
    setShowVerifyDialog(false);
    setVerifyResult(null);
    
    // Refresh the series data after successful verification
    if (seriesId) {
      await queryClient.invalidateQueries({ 
        queryKey: ['series', 'detail', seriesId] 
      });
    }
  };

  // Handler for cleanup dialog cancel
  const handleCleanupCancel = () => {
    setShowCleanupDialog(false);
    setVerifyResult(null);
  };

  // Handler for cleanup confirmation
  const handleCleanupConfirm = async () => {
    if (!seriesId) return;
    
    try {
      
      await cleanupSeries.mutateAsync(seriesId);
      
      
      // Refresh the series data after cleanup
      await queryClient.invalidateQueries({ 
        queryKey: ['series', 'detail', seriesId] 
      });
      
    } catch (error) {
      console.error('Failed to cleanup series:', error);
    } finally {
      setShowCleanupDialog(false);
      setVerifyResult(null);
    }
  };

  // Helper function to get status display text for archive results
  const getArchiveResultDisplay = (result: ArchiveResult) => {
    switch (result) {
      case ArchiveResult.Fine:
        return { text: 'Fine', color: 'text-green-600' };
      case ArchiveResult.NotAnArchive:
        return { text: 'Not an Archive', color: 'text-red-600' };
      case ArchiveResult.NoImages:
        return { text: 'No Images', color: 'text-yellow-600' };
      case ArchiveResult.NotFound:
        return { text: 'Not Found', color: 'text-red-600' };
      case ArchiveResult.Unreadable:
        return { text: "Couldn't read (kept)", color: 'text-yellow-600' };
      default:
        return { text: 'Unknown', color: 'text-gray-600' };
    }
  };

  // Helper function to update with explicit fromChapter value
  const updateSeriesWithFromChapter = async (providerId: string, fromChapterValue: string) => {
    if (!series) return;
    
    try {
      // Create a temporary modified fromChapters object with the new value
      const effectiveFromChapters = {
        ...providerFromChapters,
        [providerId]: fromChapterValue
      };
      
      // Create updated series object with current state
      const updatedSeries = {
        ...series,
        pausedDownloads: pausedDownloads,
        providers: series.providers.map(provider => {
          const switches = providerSwitches[provider.id];
          // Use the modified fromChapter value for the specific provider
          const currentFromChapterValue = provider.id === providerId ? 
            fromChapterValue : 
            providerFromChapters[provider.id];
          
          const updatedProvider = {
            ...provider,
            isDisabled: provider.isUninstalled ? true : (providerDisabledStates[provider.id] ?? provider.isDisabled),
            isDeleted: providerDeletedStates[provider.id] ?? false,
            fromChapter: currentFromChapterValue !== undefined ? parseFloat(currentFromChapterValue || "0") : provider.fromChapter,
            useTitle: switches?.useTitle ?? provider.useTitle,
            useCover: switches?.useCover ?? provider.useCover,
            isStorage: switches?.useStorage ?? provider.isStorage,
            useStatus: switches?.useStatus ?? provider.useStatus,
          };
          
          
          return updatedProvider;
        })
      };

      // Call backend update using the mutation hook
      const result = await updateSeriesMutation.mutateAsync(updatedSeries);

      // Update local state with the response from backend
      // This ensures that if the backend changed any values (like fromChapter), the UI reflects them
      if (result && result.providers) {
        const updatedFromChapters: Record<string, string> = {};
        const updatedDisabledStates: Record<string, boolean> = {};
        
        result.providers.forEach(provider => {
          updatedFromChapters[provider.id] = provider.fromChapter?.toString() || "";
          // Update disabled states with backend response
          updatedDisabledStates[provider.id] = provider.isUninstalled ? true : (provider.isDisabled ?? false);
        });
        
        
        // Update the fromChapter state with values from backend response
        setProviderFromChapters(updatedFromChapters);
        
        // Update the disabled states with values from backend response
        setProviderDisabledStates(prev => ({
          ...prev,
          ...updatedDisabledStates
        }));
        
        // Also update pausedDownloads in case it was changed by backend
        setPausedDownloads(result.pausedDownloads ?? false);
      }
      
      // Use optimistic update instead of invalidation
      if (result) {
        queryClient.setQueryData(['series', 'detail', series.id], result);
      }
      
      // Only refetch series data if provider count actually changed
      const hasDeletedProviders = updatedSeries.providers.some((p: any) => p.isDeleted);
      const providerCountChanged = result && result.providers.length !== series.providers.length;
      if (hasDeletedProviders && providerCountChanged) {
        await queryClient.invalidateQueries({ 
          queryKey: ['series', 'detail', series.id] 
        });
      }

    } catch (error) {
      saveFailed(error);
    }
  };

  const updateSeriesWithCompleteState = async (overrideSwitches?: Record<string, { useTitle?: boolean; useCover?: boolean; useStorage?: boolean; useStatus?: boolean }>) => {
    if (!series) return;

    try {
      const providersToUpdate = series.providers.map(provider => {
        // Use override switches if provided, otherwise use current state
        const currentSwitches = overrideSwitches?.[provider.id] ? 
          { ...providerSwitches[provider.id], ...overrideSwitches[provider.id] } : 
          providerSwitches[provider.id];
        const currentDisabledState = providerDisabledStates[provider.id];
        const currentFromChapter = providerFromChapters[provider.id];
        
        const updatedProvider = {
          ...provider,
          useTitle: currentSwitches?.useTitle ?? provider.useTitle,
          useCover: currentSwitches?.useCover ?? provider.useCover,
          isStorage: currentSwitches?.useStorage ?? provider.isStorage,
          useStatus: currentSwitches?.useStatus ?? provider.useStatus,
          isDisabled: currentDisabledState ?? provider.isDisabled,
          fromChapter: currentFromChapter !== undefined ? 
            (currentFromChapter === "" ? undefined : parseFloat(currentFromChapter)) : 
            provider.fromChapter
        };
        return updatedProvider;
      });

      const updatedSeries = {
        ...series,
        providers: providersToUpdate,
        pausedDownloads: pausedDownloads
      };

      const result = await updateSeriesMutation.mutateAsync(updatedSeries);
      
      if (result && result.providers) {
        
        // Sync local state with backend response
        const newSwitches: Record<string, { useTitle: boolean; useCover: boolean; useStorage: boolean; useStatus: boolean }> = {};
        const newDisabledStates: Record<string, boolean> = {};
        const newFromChapters: Record<string, string> = {};
        
        result.providers.forEach(provider => {
          newSwitches[provider.id] = {
            useTitle: provider.useTitle,
            useCover: provider.useCover,
            useStorage: provider.isStorage,
            useStatus: provider.useStatus
          };
          newDisabledStates[provider.id] = provider.isDisabled;
          newFromChapters[provider.id] = provider.fromChapter?.toString() || "";
        });
        
        setProviderSwitches(newSwitches);
        setProviderDisabledStates(newDisabledStates);
        setProviderFromChapters(newFromChapters);
      } else {
        console.error(`Failed to update series with complete state: no result received`);
      }
    } catch (error) {
      saveFailed(error);
    }
  };
  
  // Handle error states first, before accessing series
  if (!seriesId) {
    return (
      <div className="flex items-center justify-center h-64">
        <div className="text-lg text-red-500">Series ID is required</div>
      </div>
    );
  }

  if (isDeleting) {
    return (
      <div className="flex items-center justify-center h-64">
        <div className="text-lg">Deleting series...</div>
      </div>
    );
  }

  if (isLoading) {
    return (
      <div className="flex items-center justify-center h-64">
        <div className="text-lg">Loading series details...</div>
      </div>
    );
  }

  if (error || !series) {
    return (
      <div className="flex flex-col items-center justify-center h-64 gap-4">
        <div className="text-lg text-red-500">
          {error ? "Error loading series" : "Series not found"}
        </div>
        <div className="flex gap-2">
          <Button variant="outline" onClick={() => void refetch()}>
            Retry
          </Button>
          <Button variant="ghost" onClick={() => router.push('/library')}>
            Back to Library
          </Button>
        </div>
      </div>
    );
  }
  
  // Derive ExistingSource array from providers for Add Sources mode
  const existingSources: ExistingSource[] = series.providers
    .filter((provider: any) => !providerDeletedStates[provider.id]) // Filter out deleted providers
    .map((provider: any) => ({
      provider: provider.provider,
      scanlator: provider.scanlator,
      mihonProviderId: provider.mihonProviderId,
      lang: provider.lang
    }));

  // Visible (non-deleted) providers array
  const visibleProviders = series.providers.filter(provider => !providerDeletedStates[provider.id]);

  return (<>
    {/* Ribbon — back nav + series title */}
    <SeriesRibbon
      seriesTitle={displayTitle}
      onBack={() => router.push('/library')}
    />

    {/* New layout: full-width hero, then 12-col grid. On desktop the whole
        thing is a viewport-height flex column so the page itself never scrolls —
        only the chapter list scrolls internally (fits any window: browser/apk/exe). */}
    <div className="w-full lg:flex lg:h-full lg:min-h-0 lg:flex-col lg:overflow-hidden">

      {/* Cinematic hero */}
      <SeriesHero
        series={series}
        displayTitle={displayTitle}
        displayThumbnail={displayThumbnail ?? ''}
        effectiveStatus={effectiveStatus}
        pausedDownloads={pausedDownloads}
        nsfw={series.nsfw ?? false}
        canEditSeries={canEdit}
        canDeleteSeries={canDelete}
        canManageDownloads={canManageDownloads}
        verifyPending={verifyIntegrity.isPending}
        refreshPending={refreshSeries.isPending}
        scanPending={scanSeries.isPending}
        onPauseToggle={handlePausedDownloadsToggle}
        onNsfwToggle={handleNsfwToggle}
        onVerify={handleVerifyIntegrityClick}
        onRefresh={handleRefreshClick}
        onScan={handleScanClick}
        onDelete={handleDeleteSeriesClick}
        onSetCategory={handleSetCategory}
        hideDecimalChapters={series.hideDecimalChapters ?? false}
        prioritizeFreeChapters={series.prioritizeFreeChapters ?? false}
        onPrioritizeFreeToggle={handlePrioritizeFreeToggle}
        autoBuyPaidChapters={series.autoBuyPaidChapters ?? null}
        autoBuyAccountDefault={parseAutoBuyPref(user?.preferences)}
        onSetAutoBuy={(v) => void handleSetAutoBuy(v)}
        onToggleHideDecimal={handleHideDecimalToggle}
      />

      {/* Main content — two-column: sources + downloads on the left, the
          always-visible chapters list on the right (stacks on mobile, with
          chapters first so the primary content leads). On desktop this region
          fills the remaining viewport height below the hero. */}
      <div className="mx-auto w-full max-w-7xl px-4 sm:px-6 py-8 sm:py-10 lg:min-h-0 lg:flex-1 lg:py-6">
        <div className="grid grid-cols-1 gap-6 lg:h-full lg:min-h-0 lg:auto-rows-fr lg:grid-cols-[minmax(320px,380px)_1fr] lg:gap-8">

          {/* Left column — source management + recent downloads (scrolls
              internally on desktop if taller than the viewport) */}
          <div className="order-2 min-w-0 space-y-6 lg:order-1 lg:min-h-0 lg:overflow-y-auto" data-tour="series-sources">
            <SourcesSection
              series={series}
              providers={visibleProviders}
              orderIds={effectiveProviderOrder}
              orderDirty={providerOrderDirty}
              applyingOrder={updateSeriesMutation.isPending}
              existingSources={existingSources}
              providerSwitches={providerSwitches}
              providerDisabledStates={providerDisabledStates}
              providerFromChapters={providerFromChapters}
              providerDeletedStates={providerDeletedStates}
              onUseTitleChange={handleUseTitleChange}
              onUseCoverChange={handleUseCoverChange}
              onUseStorageChange={handleUseStorageChange}
              onUseStatusChange={handleUseStatusChange}
              onFromChapterChange={handleFromChapterChange}
              onEnableDisable={handleDisabledChange}
              onDelete={handleDeleteProvider}
              onMoveProvider={handleMoveProvider}
              onReorderProviders={handleReorderProviders}
              onApplyOrder={handleApplyProviderOrder}
              onRevertToDefault={handleRevertToDefault}
              canEdit={canEdit}
            />

            <DownloadsPanel seriesId={series.id} isDeleting={isDeleting} />
          </div>

          {/* Right column — the chapters list (fills column height on desktop) */}
          <div className="order-1 min-w-0 lg:order-2 lg:min-h-0" data-tour="series-chapters">
            <ChaptersSection
              seriesId={series.id}
              paused={pausedDownloads}
              canManage={canManageDownloads}
            />
          </div>

        </div>
      </div>
    </div>

    {/* Delete Series Confirmation Dialog */}
    <Dialog open={showDeleteDialog} onOpenChange={setShowDeleteDialog}>
      <DialogContent className="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Delete Series</DialogTitle>
          <DialogDescription>
            Are you sure you want to delete "{displayTitle}"? This action cannot be undone.
          </DialogDescription>
        </DialogHeader>
        
        <div className="flex items-center space-x-2 py-4">
          <Switch
            id="delete-physical-files"
            checked={deletePhysicalFiles}
            onCheckedChange={setDeletePhysicalFiles}
          />
          <Label htmlFor="delete-physical-files" className="text-sm font-medium leading-none peer-disabled:cursor-not-allowed peer-disabled:opacity-70">
            Also delete Physical Files
          </Label>
        </div>
        
        <DialogFooter className="flex flex-col-reverse sm:flex-row sm:justify-end sm:space-x-2">
          <Button 
            variant="outline" 
            onClick={handleDeleteSeriesCancel}
            disabled={deleteSeries.isPending}
          >
            Cancel
          </Button>
          <Button 
            variant="destructive" 
            onClick={handleDeleteSeriesConfirm}
            disabled={deleteSeries.isPending}
            className="flex items-center gap-2"
          >
            {deleteSeries.isPending ? (
              <>
                <div className="h-4 w-4 animate-spin rounded-full border-2 border-background border-t-transparent" />
                Deleting...
              </>
            ) : (
              <>
                <Trash2 className="h-4 w-4" />
                Delete
              </>
            )}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    {/* Verify Integrity Success Dialog */}
    {showVerifyDialog && verifyResult?.success && (
      <Dialog open={showVerifyDialog} onOpenChange={setShowVerifyDialog}>
        <DialogContent className="sm:max-w-md">
          <DialogHeader>
            <DialogTitle className="flex items-center gap-2">
              <ShieldCheck className="h-5 w-5 text-green-600" />
              Integrity Verification Complete
            </DialogTitle>
          </DialogHeader>
          
          <div className="py-4">
            <p className="text-sm text-muted-foreground">
              The integrity verification completed successfully. All files are in good condition.
            </p>
          </div>
          
          <DialogFooter className="flex justify-end gap-2">
            <Button 
              variant="default" 
              onClick={handleVerifyDialogClose}
            >
              OK
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    )}

    {/* Cleanup Confirmation Dialog - shown when verification finds issues */}
    {showCleanupDialog && verifyResult && !verifyResult.success && (
      <Dialog open={showCleanupDialog} onOpenChange={setShowCleanupDialog}>
        <DialogContent className="sm:max-w-lg">
          <DialogHeader>
            <DialogTitle className="flex items-center gap-2">
              <Trash2 className="h-5 w-5 text-red-600" />
              File Issues Found
            </DialogTitle>
            <DialogDescription>
              The following issues were found with the series files. You can delete these problematic files to clean up the series.
            </DialogDescription>
          </DialogHeader>
          
          <div className="py-4 max-h-60 overflow-y-auto">
            <div className="space-y-2">
              {verifyResult?.badFiles?.map((result: any, index: number) => {
                const displayResult = getArchiveResultDisplay(result.result);
                return (
                  <div key={index} className="flex items-center gap-2 p-2 bg-secondary rounded">
                    <div className={`h-6 w-6 rounded-full flex items-center justify-center bg-red-100`}>
                      <div className="h-2.5 w-2.5 rounded-full bg-red-600" />
                    </div>
                    <div className="text-sm flex-1">
                      <div className="font-medium truncate" title={result.filename}>
                        {result.filename}
                      </div>
                      <div className={`text-xs ${displayResult.color}`}>
                        {displayResult.text}
                      </div>
                    </div>
                  </div>
                );
              })}
            </div>
          </div>
          
          <DialogFooter className="flex flex-col sm:flex-row sm:justify-end sm:space-x-2">
            <Button 
              variant="outline" 
              onClick={handleCleanupCancel}
            >
              Cancel
            </Button>
            <Button 
              variant="destructive" 
              onClick={handleCleanupConfirm}
              disabled={cleanupSeries.isPending}
              className="flex items-center gap-2"
            >
              <Trash2 className="h-4 w-4" />
              {cleanupSeries.isPending ? "Cleaning..." : "Delete Files"}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    )}
  </>  );
}
