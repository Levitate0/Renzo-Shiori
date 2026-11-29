/**
 * Configuration utilities for API and SignalR connections
 */

export interface ApiConfig {
  baseUrl: string;
  isAbsolute: boolean;
}


/**
 * Determines the appropriate base URL for API and SignalR connections
 *
 * Logic:
 * - In development: always use http://127.0.0.1:9833
 * - In production: always relative paths (the page and the API share an origin).
 *
 * @returns Configuration object with baseUrl and isAbsolute flag
 */
export function getApiConfig(): ApiConfig {
  // Only run in browser environment
  if (typeof window === 'undefined') {
    return {
      baseUrl: '',
      isAbsolute: false
    };
  }

  if (process.env.NODE_ENV === 'development') {
    return {
      baseUrl: 'http://127.0.0.1:9833',
      isAbsolute: true
    };
  }

  // Always relative: the page is served by the server it talks to. Using the
  // External Domain here pinned every call to it, so a mistyped domain left
  // the app (and the settings page that would fix it) unable to load, and LAN
  // use went out through the tunnel (review finding 113). The setting still
  // drives the links the server writes (invites, OPDS).
  return {
    baseUrl: '',
    isAbsolute: false
  };
}

/**
 * Builds a complete URL for API endpoints
 * @param endpoint - The API endpoint (e.g., '/api/series')
 * @returns Complete URL
 */
export function buildApiUrl(endpoint: string): string {
  const config = getApiConfig();
  return config.baseUrl ? `${config.baseUrl}${endpoint}` : endpoint;
}

/**
 * Builds a complete URL for SignalR hub connections
 * @param hubPath - The hub path (e.g., '/progress')
 * @returns Complete URL
 */
export function buildSignalRUrl(hubPath: string): string {
  const config = getApiConfig();
  return config.baseUrl ? `${config.baseUrl}${hubPath}` : hubPath;
}
