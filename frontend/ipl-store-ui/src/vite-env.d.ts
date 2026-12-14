/// <reference types="vite/client" />

interface ImportMetaEnv {
  /** API base, e.g. http://localhost:5080/api/v1. Defaults to same-origin /api/v1 (reverse proxy in Docker/Azure). */
  readonly VITE_API_BASE_URL?: string;
}
