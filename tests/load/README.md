# Load test

[`flood.cs`](flood.cs) sends reports at a fixed rate, measures HTTP, verdict and block latency, then checks every author's counter and block. [Capacity](../../docs/capacity.md) has the targets and results.

```sh
dotnet run -c Release tests/load/flood.cs -- <reports per second> <seconds>
```

It prints one JSON line and lists every ten-second window whose HTTP p95 exceeds 250 ms. The exit code is nonzero after an HTTP error, a lost or extra report or a missing block. **Compare the latencies with the targets yourself.** The comment at the top of the file describes the settings. Users and posts are created first, about one post for every five reports, and stay in the databases.

Freshly started APIs are slow. Send a minute of light load first and discard it.

## Local

[`scale.yml`](scale.yml) runs a separate stack on ten logical CPUs, with two Reports and two Moderation instances. Docker assigns host ports from the ranges in the file, so list them before starting the driver.

```sh
docker compose -p flagwise-scale -f docker-compose.yml -f tests/load/scale.yml up -d --build --wait
docker compose -p flagwise-scale ps --format "{{.Service}} {{.Ports}}"

ACCOUNTS=http://127.0.0.1:17110 POSTS=http://127.0.0.1:17120 REPORTS=http://127.0.0.1:17130,http://127.0.0.1:17131 \
  dotnet run -c Release tests/load/flood.cs -- 2000 60

docker compose -p flagwise-scale -f docker-compose.yml -f tests/load/scale.yml down -v
```

The last command deletes only this stack and its data. Keep the computer otherwise idle, and record the commit, hardware and settings with the results.

## Staging

The driver VM has no .NET SDK and no internet access. Publish a self-contained build and copy it over.

```sh
dotnet publish tests/load/flood.cs -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o flood
gcloud compute scp flood/flood forum-reports-driver:/tmp/flood --zone europe-central2-a --tunnel-through-iap
gcloud compute ssh forum-reports-driver --zone europe-central2-a --tunnel-through-iap --command \
  "chmod +x /tmp/flood && ACCOUNTS=http://10.10.0.20:5101 POSTS=http://10.10.0.20:5102 REPORTS=http://10.10.0.20:5103 /tmp/flood 2000 600"
```

For a fixed group size set `min_replicas` equal to `max_replicas`. Empty the databases between long runs with `terraform output data_reset_command`, and [pause staging](../../terraform/README.md#pause-staging) afterwards.
