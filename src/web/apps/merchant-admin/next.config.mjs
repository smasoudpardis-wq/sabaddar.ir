/** @type {import('next').NextConfig} */
// NEXT_OUTPUT=standalone is set by the container build (deploy/docker/Dockerfile.web): a self-contained server folder instead of node_modules.
const nextConfig = { poweredByHeader: false, reactStrictMode: true, output: process.env.NEXT_OUTPUT || undefined };
export default nextConfig;
