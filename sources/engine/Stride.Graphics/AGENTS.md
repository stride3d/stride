# Graphics

- Resource barriers are explicit. When a resource needs a layout transition, add `commandList.ResourceBarrierTransition(resource, BarrierLayout.X)` in the renderer that knows the life of the resource (`ForwardRenderer`, an image effect, the shadow map renderer, in `Stride.Engine` or `Stride.Rendering`), right before the draw or dispatch that needs it. Don't add an automatic transition pass to `CommandList`: it hides the cost and the intent of each transition.
- Copies and uploads (`SetData`, `UpdateSubResource`, `Copy`...) need no barrier from the caller: each backend puts the resource back after the copy, a texture in the layout it had, a buffer ready for every use its flags allow. Keep this the same on every API.
- A depth buffer that stays bound as depth-stencil and is also sampled uses `BarrierLayout.DepthStencilRead`.
- Test a change on each API it touches, with `STRIDE_GRAPHICS_API=<Api>` (see the root [AGENTS.md](../../../AGENTS.md)). Rebuild the test project first: it has its own copy of `Stride.Graphics.dll`.
