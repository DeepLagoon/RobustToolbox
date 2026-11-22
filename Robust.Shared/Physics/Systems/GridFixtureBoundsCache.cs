using Robust.Shared.Maths;
using Robust.Shared.Physics.Collision.Shapes;

namespace Robust.Shared.Physics.Systems;

/// <summary>
/// Stack-local cache for a grid fixture's first child during one broadphase pass.
/// Invalidate before collision callbacks, which may change the shape in place.
/// Other children retain their normal independent bounds calculation.
/// </summary>
internal struct GridFixtureBoundsCache
{
    private IPhysShape? _shape;
    private Transform _transform;
    private Box2 _bounds;

    public Box2 GetBounds(IPhysShape shape, Transform transform, int childIndex)
    {
        if (childIndex != 0)
            return shape.ComputeAABB(transform, childIndex);

        if (ReferenceEquals(_shape, shape) && _transform.Position == transform.Position
            && _transform.Quaternion2D.C == transform.Quaternion2D.C
            && _transform.Quaternion2D.S == transform.Quaternion2D.S)
            return _bounds;

        _bounds = shape.ComputeAABB(transform, childIndex);
        _shape = shape;
        _transform = transform;
        return _bounds;
    }

    public void Invalidate() => _shape = null;
}
