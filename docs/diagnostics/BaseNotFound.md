# Diagnostics warning BaseNotFound

> The base [*base*] of this asset is not in the session. The asset keeps its values, but changes of [*base*] no longer reach it. Restore [*base*], or unlink the asset from it: Clear archetype for an archetype, Break link for the parts of a prefab or a UI library.

Reported by Game Studio when it opens a project and when assets are added to it, since Stride 4.5.

## Explanation

An asset can take its values from another asset, its base:

- An asset made with **Create derived asset** has an archetype: the asset it derives from.
- An entity of a scene or a prefab can be an instance of a prefab: it takes its values from an entity of that prefab. In the same way, a UI element can be an instance of an element of a UI library.

Game Studio finds the base by its id. This warning means that no asset of the project has that id: the file of the base was deleted, or moved out of the project, or is in a package that the project no longer references.

The asset keeps all its values, because its file holds them all, not only those that differ from the base. What is lost is the link: a change of the base no longer reaches the asset.

You can still edit the asset. Game Studio records your edits as overrides of the base, as it does when the base is there. When the base comes back, the asset keeps these edits and takes its other values from the base again.

## Solution

Do one of these:

- Restore the base asset, with its id: from source control, from a backup, or by adding again the package that holds it.
- Unlink the asset from the base. It keeps its values, and the warning goes away:
  - For an archetype, select the asset in the asset view and choose **Clear archetype**.
  - For the entities of a missing prefab, select them in the scene or prefab editor and choose **Break link to prefab**. For the elements of a missing UI library, choose **Break link to library** in the UI editor.
