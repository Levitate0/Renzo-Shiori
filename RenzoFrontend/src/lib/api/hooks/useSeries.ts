import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { seriesService } from '@/lib/api/services/seriesService';
import { type FullSeries, type SeriesInfo, type SeriesExtendedInfo, type ProviderMatch, type AugmentedResponse, type LatestSeriesInfo, type LatestGenre, type SearchSource, type SeriesIntegrityResult, type ChapterDetail, type UpdateFeedItem, type HistoryFeedItem } from '@/lib/api/types';

/**
 * Hook to get available search sources (for search and filtering)
 */
export const useSearchSources = () => {
  return useQuery({
    queryKey: ['search', 'sources'],
    queryFn: () => seriesService.getSearchSources(),
    staleTime: 5 * 60 * 1000, // 5 minutes
  });
};

/**
 * Hook to add series with full details to the library
 */
export const useAddSeries = () => {
  const queryClient = useQueryClient();
  
  return useMutation({
    mutationFn: (augmentedResponse: AugmentedResponse) => seriesService.addSeries(augmentedResponse),
    onSuccess: () => {
      // Invalidate library query to refetch
      void queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
    },
  });
};

/**
 * Hook to get library series (now returns SeriesInfo[])
 */
export const useLibrary = (viewAll = false) => {
  return useQuery<SeriesInfo[]>({
    queryKey: ['series', 'library', viewAll],
    queryFn: () => seriesService.getLibrary(viewAll),
    staleTime: 30 * 1000, // 30 seconds - keep data fresh since series status changes affect tab counts
    refetchOnWindowFocus: true, // Refetch when user returns to the library page
  });
};

/**
 * Hook to get individual series by ID with extended information
 */
export const useSeriesById = (id: string, enabled = true) => {
  return useQuery<SeriesExtendedInfo>({
    queryKey: ['series', 'detail', id],
    queryFn: () => seriesService.getSeriesById(id),
    enabled: enabled && !!id,
    staleTime: 5 * 60 * 1000, // 5 minutes
  });
};


/**
 * Hook to get provider match information by provider ID
 */
export const useProviderMatch = (providerId: string, enabled = true) => {
  return useQuery<ProviderMatch | null>({
    queryKey: ['series', 'match', providerId],
    queryFn: () => seriesService.getMatch(providerId),
    enabled: enabled && !!providerId,
    staleTime: 5 * 60 * 1000, // 5 minutes
  });
};

/**
 * Hook to set provider match information
 */
export const useSetProviderMatch = () => {
  const queryClient = useQueryClient();
  
  return useMutation({
    mutationFn: (providerMatch: ProviderMatch) => seriesService.setMatch(providerMatch),
    onSuccess: (_, variables) => {
      // Invalidate the specific provider match query
      void queryClient.invalidateQueries({ 
        queryKey: ['series', 'match', variables.id] 
      });
      // Also invalidate series details which might contain match information
      void queryClient.invalidateQueries({ 
        queryKey: ['series', 'detail'] 
      });
    },
  });
};

/** Cache-key fragment for a hidden-status list (order-insensitive). Shared with Browse's idle refresh. */
export const statusKey = (s?: number[]) => [...(s ?? [])].sort((a, b) => a - b).join(",");

/**
 * Hook to get latest series from cloud providers
 * @param start Starting index for pagination
 * @param count Number of items to return
 * @param sourceId Optional source ID filter
 * @param keyword Optional keyword filter
 * @param genres Optional tag/genre filter; a row must carry every supplied tag (AND semantics)
 * @param excludeGenres Optional negative tag filter; a row carrying ANY of these is dropped
 * @param excludeStatuses Optional SeriesStatus values to hide
 * @param enabled Whether the query should be enabled
 */
export const useLatest = (
  start: number,
  count: number,
  sourceId?: string,
  keyword?: string,
  genres?: string[],
  excludeGenres?: string[],
  excludeStatuses?: number[],
  enabled = true
) => {
  // Normalize each half of the tag filter into a stable cache-key fragment so
  // identical selections (order/case/whitespace aside) share a cache entry.
  // The two are SEPARATE key fragments on purpose: {include:[A]} and
  // {exclude:[A]} are opposite queries, and flattening them into one list would
  // collide them onto the same cache entry.
  const normalizeKey = (tags?: string[]) =>
    (tags ?? [])
      .map((g) => g.trim().toLowerCase())
      .filter((g) => g.length > 0)
      .sort();
  const genreKey = normalizeKey(genres);
  const excludeGenreKey = normalizeKey(excludeGenres);

  return useQuery<LatestSeriesInfo[]>({
    queryKey: ['series', 'latest', start, count, sourceId, keyword, genreKey, excludeGenreKey, statusKey(excludeStatuses)],
    queryFn: () => seriesService.getLatest(start, count, sourceId, keyword, genres, excludeGenres, excludeStatuses),
    enabled,
    staleTime: 2 * 60 * 1000, // 2 minutes - latest content changes frequently
    refetchInterval: 5 * 60 * 1000, // Auto-refetch every 5 minutes for fresh content
  });
};

/**
 * Hook to get the distinct tags/genres available in the cached "Latest" cloud
 * catalogue, each with its occurrence count. Backing data for the browse tag filter.
 */
export const useLatestGenres = () => {
  return useQuery<LatestGenre[]>({
    queryKey: ['series', 'latest', 'genres'],
    queryFn: () => seriesService.getLatestGenres(),
    staleTime: 5 * 60 * 1000, // 5 minutes
  });
};

/**
 * Hook to get the "Updates" feed (recently downloaded chapters / added series)
 */
/**
 * Reading history. Longer staleTime than Updates: history only changes when the
 * user themselves reads something, so there is nothing to poll for.
 */
export const useHistoryFeed = (start: number, count: number, viewAll = false) => {
  return useQuery<HistoryFeedItem[]>({
    queryKey: ['series', 'history', start, count, viewAll],
    queryFn: () => seriesService.getHistory(start, count, viewAll),
    staleTime: 60 * 1000,
    refetchOnWindowFocus: true,
  });
};

export const useUpdatesFeed = (start: number, count: number, viewAll = false) => {
  return useQuery<UpdateFeedItem[]>({
    queryKey: ['series', 'updates', start, count, viewAll],
    queryFn: () => seriesService.getUpdates(start, count, viewAll),
    staleTime: 30 * 1000, // 30 seconds
    refetchOnWindowFocus: true,
  });
};

/**
 * Hook to update series information
 */
export const useUpdateSeries = () => {
  const queryClient = useQueryClient();
  
  return useMutation({
    mutationFn: (seriesData: SeriesExtendedInfo) => seriesService.updateSeries(seriesData),
    onSuccess: (updatedSeries) => {
      // Update the specific series in the cache
      queryClient.setQueryData(['series', 'detail', updatedSeries.id], updatedSeries);
      // Invalidate library query to refetch
      void queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
    },
  });
};

/**
 * Hook to delete series from the library
 */
export const useDeleteSeries = () => {
  const queryClient = useQueryClient();
  
  return useMutation({
    mutationFn: ({ id, alsoPhysical }: { id: string; alsoPhysical: boolean }) => 
      seriesService.deleteSeries(id, alsoPhysical),
    onSuccess: (_, variables) => {
      // Remove the specific series from the cache
      queryClient.removeQueries({ queryKey: ['series', 'detail', variables.id] });
      // Invalidate library query to refetch
      void queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
    },
  });
};

/**
 * Hook to verify series integrity
 */
export const useVerifyIntegrity = () => {
  return useMutation({
    mutationFn: (id: string) => seriesService.verifyIntegrity(id),
  });
};

/**
 * Hook to cleanup series files with integrity issues
 */
export const useCleanupSeries = () => {
  const queryClient = useQueryClient();
  
  return useMutation({
    mutationFn: (id: string) => seriesService.cleanupSeries(id),
    onSuccess: (_, id) => {
      // Invalidate the specific series detail to refetch updated data
      void queryClient.invalidateQueries({ queryKey: ['series', 'detail', id] });
      // Also invalidate library query in case this affects the series list
      void queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
    },
  });
};

/**
 * Hook to set the release cadence for a series (user override).
 * Invalidates both the series detail and status queries.
 */
export const useSetSeriesCadence = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: ({ seriesId, cadenceDays }: { seriesId: string; cadenceDays: number | null }) =>
      seriesService.setCadence(seriesId, cadenceDays),
    onSuccess: (_, { seriesId }) => {
      void queryClient.invalidateQueries({ queryKey: ['series', 'detail', seriesId] });
      void queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
      void queryClient.invalidateQueries({ queryKey: ['status'] });
    },
  });
};

/**
 * Hook to trigger an immediate metadata + new-chapter refresh for a single series
 */
export const useRefreshSeries = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (id: string) => seriesService.refreshSeries(id),
    onSuccess: (_, id) => {
      // The refresh runs asynchronously on the backend; invalidate so the detail
      // (and library tab counts) pick up new metadata/chapters once jobs complete.
      void queryClient.invalidateQueries({ queryKey: ['series', 'detail', id] });
      void queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
    },
  });
};

/**
 * Hook to manually scan a SINGLE series for new chapters now — enqueues an
 * immediate per-provider GetChapters, bypassing the recurring schedule.
 */
export const useScanSeries = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (id: string) => seriesService.scanSeries(id),
    onSuccess: (_, id) => {
      // Jobs run asynchronously; invalidate so the detail picks up new chapters as they land.
      void queryClient.invalidateQueries({ queryKey: ['series', 'detail', id] });
      void queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
    },
  });
};

/**
 * Hook to get the unified, series-level chapter list (merged across every source).
 * Lazy: pass `enabled` so it only fetches when the Chapters section is expanded.
 */
export const useSeriesChapters = (seriesId: string, enabled = true) => {
  return useQuery<ChapterDetail[]>({
    queryKey: ['series', 'chapters', seriesId],
    queryFn: () => seriesService.getSeriesChapters(seriesId),
    enabled: enabled && !!seriesId,
    staleTime: 60 * 1000, // 1 minute
  });
};

/**
 * Hook to re-download (or download) a single chapter. Omit `providerId` for the priority default
 * source; pass it to force a specific source. On success the chapters + detail queries are
 * invalidated so attribution/missing state refreshes once the download job completes.
 */
export const useRedownloadChapter = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: ({ seriesId, chapterNumber, providerId }: { seriesId: string; chapterNumber: number; providerId?: string }) =>
      seriesService.redownloadChapter(seriesId, chapterNumber, providerId),
    onSuccess: (_, variables) => {
      void queryClient.invalidateQueries({ queryKey: ['series', 'chapters', variables.seriesId] });
      void queryClient.invalidateQueries({ queryKey: ['series', 'detail', variables.seriesId] });
    },
  });
};

/**
 * Hook to queue a download of every not-yet-downloaded chapter for a series.
 * On success the chapters + detail queries are invalidated so missing/attribution
 * state refreshes as the download jobs complete.
 */
export const useDownloadAllChapters = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (seriesId: string) => seriesService.downloadAll(seriesId),
    onSuccess: (_, seriesId) => {
      void queryClient.invalidateQueries({ queryKey: ['series', 'chapters', seriesId] });
      void queryClient.invalidateQueries({ queryKey: ['series', 'detail', seriesId] });
    },
  });
};

/**
 * Hook to delete downloaded chapter files for a series. Pass chapterNumbers to
 * delete a selection, or omit for all. Chapters + detail queries are invalidated
 * so downloaded/missing state refreshes immediately.
 */
export const useDeleteDownloads = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: ({ seriesId, chapterNumbers }: { seriesId: string; chapterNumbers?: number[] }) =>
      seriesService.deleteDownloads(seriesId, chapterNumbers),
    onSuccess: (_, variables) => {
      void queryClient.invalidateQueries({ queryKey: ['series', 'chapters', variables.seriesId] });
      void queryClient.invalidateQueries({ queryKey: ['series', 'detail', variables.seriesId] });
    },
  });
};

/**
 * Hook to update all series naming, filenames and ComicInfo.xml
 */
export const useUpdateAllSeries = () => {
  const queryClient = useQueryClient();
  
  return useMutation({
    mutationFn: () => seriesService.updateAllSeries(),
    onSuccess: () => {
      // Invalidate library query to refetch updated data
      void queryClient.invalidateQueries({ queryKey: ['series', 'library'] });
    },
  });
};
