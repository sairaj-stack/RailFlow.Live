// k6 run -e BASE_URL=https://your-deployment LoadTests/booking-search.js
// Search workload only: booking load requires authenticated per-VU users and scoped test inventory.
import http from 'k6/http';
import { check, sleep } from 'k6';
export const options={stages:[{duration:'30s',target:100},{duration:'60s',target:500},{duration:'30s',target:0}],thresholds:{http_req_failed:['rate<0.01'],http_req_duration:['p(95)<1000']}};
export default function(){const date=new Date(Date.now()+86400000).toISOString().slice(0,10);const r=http.get(`${__ENV.BASE_URL}/api/search?from=1&to=3&date=${date}`);check(r,{'search OK':x=>x.status===200});sleep(1)}
