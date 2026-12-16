# PowerShell 7. Creates the local cluster when it is missing, then builds and installs the current code.
# Safe to repeat. Delete everything with: kind delete cluster --name flagwise
param([switch]$SkipBuild)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

$root = (Resolve-Path "$PSScriptRoot/../..").Path
$nodeImage = 'kindest/node:v1.36.4@sha256:099e049362a1526b2db71494e1947aae99bd16290d7c895f2b7ea312e3cbfaed'
$metricsServer = 'https://github.com/kubernetes-sigs/metrics-server/releases/download/v0.9.1/components.yaml'
$postgresOperator = 'https://github.com/cloudnative-pg/cloudnative-pg/releases/download/v1.31.0/cnpg-1.31.0.yaml'
$externalImages = 'rabbitmq:4-management', 'ghcr.io/cloudnative-pg/cloudnative-pg:1.31.0', 'ghcr.io/cloudnative-pg/postgresql:18.6-minimal-trixie'
$namespace = 'flagwise'
# Never act on whichever cluster happens to be selected.
$kube = '--context', 'kind-flagwise'
$services = 'accounts', 'posts', 'reports', 'moderation'

if ('flagwise' -notin @(kind get clusters)) {
    kind create cluster --config "$PSScriptRoot/cluster.yaml" --image $nodeImage --wait 120s
}

if (!$SkipBuild) {
    foreach ($service in $services) {
        $name = $service.Substring(0, 1).ToUpperInvariant() + $service.Substring(1)
        docker build --quiet --build-arg "SERVICE=$name" -t "flagwise-${service}:kind" $root
    }
    docker build --quiet -t flagwise-pgbouncer:kind "$root/docker/pgbouncer"
}

# An archive for one platform: kind cannot load multi-platform images from Docker's containerd store.
$archive = Join-Path ([IO.Path]::GetTempPath()) "flagwise-images-$PID.tar"
try {
    foreach ($image in $externalImages) {
        if (!(docker images --quiet $image)) { docker pull --quiet $image }
    }
    $images = @($services | ForEach-Object { "flagwise-${_}:kind" }) + 'flagwise-pgbouncer:kind' + $externalImages
    docker save --platform linux/amd64 --output $archive @images
    kind load image-archive $archive --name flagwise
}
finally { Remove-Item $archive -ErrorAction SilentlyContinue }

# The autoscaler reads CPU use from metrics-server. kind's kubelets use self-signed certificates.
if (!(kubectl @kube -n kube-system get deployment metrics-server --ignore-not-found -o name)) {
    kubectl @kube apply -f $metricsServer
    kubectl @kube -n kube-system patch deployment metrics-server --type json `
        --patch '[{"op":"add","path":"/spec/template/spec/containers/0/args/-","value":"--kubelet-insecure-tls"}]'
}

# The PostgreSQL operator. Two replicas, so that losing one node cannot take both the primary and its only supervisor.
if (!(kubectl @kube -n cnpg-system get deployment cnpg-controller-manager --ignore-not-found -o name)) {
    kubectl @kube apply --server-side -f $postgresOperator
    kubectl @kube -n cnpg-system patch deployment cnpg-controller-manager --type json `
        --patch '[{"op":"replace","path":"/spec/replicas","value":2},{"op":"replace","path":"/spec/template/spec/containers/0/imagePullPolicy","value":"IfNotPresent"}]'
}
kubectl @kube -n cnpg-system rollout status deployment/cnpg-controller-manager --timeout 180s

function Set-Object([string[]]$Create) {
    kubectl @kube -n $namespace create @Create --dry-run=client -o yaml | kubectl @kube apply -f -
}

kubectl @kube create namespace $namespace --dry-run=client -o yaml | kubectl @kube apply -f -
# The API server rejects any pod that is privileged, runs as root or keeps extra capabilities.
kubectl @kube label namespace $namespace pod-security.kubernetes.io/enforce=restricted --overwrite

# Throwaway passwords, the same as in docker-compose.yml.
$password = 'forum-local-dev'
Set-Object 'secret', 'generic', 'rabbitmq', '--from-literal=RABBITMQ_DEFAULT_USER=forum', "--from-literal=RABBITMQ_DEFAULT_PASS=$password"
Set-Object 'secret', 'generic', 'rabbitmq-cookie', "--from-literal=cookie=$password"
foreach ($service in $services) {
    Set-Object 'secret', 'generic', "postgres-$service", '--type=kubernetes.io/basic-auth', "--from-literal=username=$service", "--from-literal=password=$password"
    Set-Object 'secret', 'generic', "flagwise-$service", "--from-literal=db-password=$password", "--from-literal=rabbitmq-password=$password"
}

kubectl @kube -n $namespace apply -f "$PSScriptRoot/postgres.yaml" -f "$PSScriptRoot/rabbitmq.yaml"
kubectl @kube -n $namespace wait cluster/postgres --for condition=Ready --timeout 300s
kubectl @kube -n $namespace wait database --all --for 'jsonpath={.status.applied}=true' --timeout 120s
kubectl @kube -n $namespace rollout status statefulset/rabbitmq --timeout 300s

# The tag never changes locally, so the image ID tells Kubernetes that a service has new code.
$revisions = foreach ($service in ($services + 'pgbouncer')) {
    $key = if ($service -eq 'pgbouncer') { 'pgbouncer' } else { "services.$service" }
    '--set-string'
    "$key.revision=$(docker image inspect --format '{{.Id}}' "flagwise-${service}:kind")"
}
helm upgrade --install flagwise "$root/deploy/chart" --kube-context kind-flagwise --namespace $namespace `
    --values "$PSScriptRoot/values.yaml" @revisions --wait --timeout 6m
kubectl @kube -n $namespace get pods -o wide
Write-Host 'Accounts 5201, Posts 5202, Reports 5203, Moderation 5204 on 127.0.0.1. Try: ./demo.ps1 -PortBase 5200'
