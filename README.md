原项目地址：
https://github.com/genechiu/GpuAnimation


# 特性
1. 通过tex2Dlod实现对动作帧数据的采样，OpenGLES2.0可用，需要SM3.0支持即可
2. GPU Instancing实现和Unity提供的保持一致，勾选材质即可开启，需要OpenGLES3.0支持
3. 提供通过fbx导出动画数据的工具和prefab，和fbx使用保持一致
4. 提供最基础的动画播放组件，以及武器等挂件支持

![Snapshot](./Snapshots/test.png)

原项目地址：
https://github.com/genechiu/GpuAnimation

 ---
1. 为什么要这么做，解决了什么问题？什么情况下，这么做？
2. gpu要做顶点动画，需要给gpu什么信息？   包含每一帧每一个骨骼动画的变换矩阵（蒙皮矩阵）数据的纹理，mesh的顶点数据里需要提供，顶点对应的骨骼索引和骨骼的权重数据，
3. 编辑器工具模拟动画的播放，从动画片段里的曲线里，取出每一帧每一个骨骼的位置，得出对应骨骼在这一帧的  locaToWorldMatrix,
    蒙皮矩阵 = 骨骼播放后在对应帧下的 locaToWorldMatrix * 骨骼在绑定姿势下（TPose）的初始的worldToLocalMatrix，
4. 把蒙皮矩阵的数据，每个矩阵存四个像素,
   记住：纹理使用的格式，RGBAHalf，一个像素占8个字节，一个通道使用2个字节浮点数表示。而且纹理不能压缩，使用任何压缩算法。避免数据失真。
5. mesh里的骨骼权重和骨骼索引数据，使用mesh的uv1和uv2两个float4四维向量记录，传入顶点着色器。

6. 注意，boneTransform.SetParent(this.transform, false);这行代码，必须使用this，代表把骨骼放到角色下面。
   参数transform代表的事武器的,必须显示加this代表当前角色，否则代表参数了，这个方法名的参数起的不好。

```c#
public class GpuAnimation : MonoBehaviour
{
     /// 参数是武器的tranform，和骨骼的名字
    public void AddWidget(Transform transform, string boneName)
    {
        if (transform != null && boneMap.ContainsKey(boneName))
        {
            Transform boneTransform = transform.Find(boneName);
            if (boneTransform == null)
            {
                boneTransform = new GameObject(boneName).transform;
                ///原项目中此处是tranform，和参数重名，优先使用参数，就不对了，应该加this
                boneTransform.SetParent(this.transform, false);
            }
            transform.SetParent(boneTransform, false);
        }
    }
}

```



