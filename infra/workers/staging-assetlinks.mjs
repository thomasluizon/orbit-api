const association = "[\n  {\n    \"relation\": [\n      \"delegate_permission/common.handle_all_urls\"\n    ],\n    \"target\": {\n      \"namespace\": \"android_app\",\n      \"package_name\": \"org.useorbit.app\",\n      \"sha256_cert_fingerprints\": [\n        \"4C:00:41:28:FC:34:AE:9A:5F:4E:F0:A5:AE:6F:25:E0:D7:F7:75:BB:B5:78:3C:62:13:44:7F:8F:42:70:F2:BB\"\n      ]\n    }\n  },\n  {\n    \"relation\": [\n      \"delegate_permission/common.handle_all_urls\"\n    ],\n    \"target\": {\n      \"namespace\": \"android_app\",\n      \"package_name\": \"org.useorbit.app.staging\",\n      \"sha256_cert_fingerprints\": [\n        \"62:AC:19:77:F5:55:4E:89:4B:09:C3:21:F6:E4:0B:C8:27:77:37:3F:0A:F8:FE:A1:F1:23:CE:67:D2:FD:59:AA\"\n      ]\n    }\n  }\n]\n";
export default {
  fetch(request) {
    const url = new URL(request.url);
    if (url.hostname !== 'app-staging.useorbit.org' || url.pathname !== '/.well-known/assetlinks.json') {
      return fetch(request);
    }
    if (request.method !== 'GET' && request.method !== 'HEAD') {
      return new Response(null, { status: 405, headers: { Allow: 'GET, HEAD' } });
    }
    return new Response(request.method === 'HEAD' ? null : association, {
      headers: {
        'Content-Type': 'application/json',
        'Cache-Control': 'public, max-age=86400',
        'X-Content-Type-Options': 'nosniff',
        'X-Orbit-Association-Source': 'static-edge',
      },
    });
  },
};
