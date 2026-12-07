using System.Text.Json;
using System.Text.Json.Nodes;

using k8s.Models;

using KubeOps.KubernetesClient;

using SnatIpOperator.Entities;

namespace SnatIpOperator.Kubernetes;

/// <summary>
/// Setzt und entfernt den Finalizer auf CiliumPodIPPools per JSON-Patch.
/// Ein Update des ganzen Objekts würde Felder verlieren, die im Modell fehlen.
/// </summary>
public sealed class FinalizerPatcher(IKubernetesClient client)
{
    public async Task AddAsync(V2Alpha1CiliumPodIpPool pool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);

        var finalizers = pool.Metadata.Finalizers ?? [];
        if (finalizers.Contains(Constants.Finalizer))
        {
            return;
        }

        var operations = new JsonArray
        {
            Test("/metadata/resourceVersion", pool.Metadata.ResourceVersion),
        };

        operations.Add(finalizers.Count == 0
            ? new JsonObject { ["op"] = "add", ["path"] = "/metadata/finalizers", ["value"] = new JsonArray(Constants.Finalizer) }
            : new JsonObject { ["op"] = "add", ["path"] = "/metadata/finalizers/-", ["value"] = Constants.Finalizer });

        await PatchAsync(pool.Name(), operations, cancellationToken);
    }

    public async Task RemoveAsync(V2Alpha1CiliumPodIpPool pool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);

        var finalizers = pool.Metadata.Finalizers ?? [];
        var index = finalizers.IndexOf(Constants.Finalizer);
        if (index < 0)
        {
            return;
        }

        var path = $"/metadata/finalizers/{index}";
        var operations = new JsonArray
        {
            Test(path, Constants.Finalizer),
            new JsonObject { ["op"] = "remove", ["path"] = path },
        };

        await PatchAsync(pool.Name(), operations, cancellationToken);
    }

    private static JsonObject Test(string path, string? value)
    {
        return new JsonObject { ["op"] = "test", ["path"] = path, ["value"] = value };
    }

    private Task<V2Alpha1CiliumPodIpPool> PatchAsync(string name, JsonArray operations, CancellationToken cancellationToken)
    {
        var patch = new V1Patch(operations.ToJsonString(JsonSerializerOptions.Default), V1Patch.PatchType.JsonPatch);
        return client.PatchAsync<V2Alpha1CiliumPodIpPool>(patch, name, cancellationToken: cancellationToken);
    }
}
