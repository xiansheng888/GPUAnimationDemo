# GPU 动画 Prefab 制作教程

本教程基于项目中的 `GpuAnimationExporter` 脚本，详细讲解如何将一个普通的骨骼动画模型，制作成可以在 GPU 上播放动画的 Prefab。

---

## 一、核心概念

### 什么是 GPU 动画？

传统的 Unity 动画使用 `SkinnedMeshRenderer`（SMR）组件播放骨骼动画，蒙皮计算在 **CPU** 端完成，当同屏角色数量增多时（如 MMO、群战场景），CPU 蒙皮成为性能瓶颈。

GPU 动画的核心思想是：**将骨骼变换矩阵预先烘焙到一张 RGBAHalf 纹理中，运行时在 Shader 里直接从纹理采样矩阵进行蒙皮计算**。这样：

- 将 `SkinnedMeshRenderer` 替换为 `MeshFilter + MeshRenderer`，每个角色的蒙皮完全在 GPU 端完成
- 配合 `#pragma multi_compile_instancing`，实现 **GPU Instancing 合批渲染**
- 大幅降低 Draw Call 数量和 CPU 开销

### 整体数据流

```
原始 FBX (SkinnedMeshRenderer + AnimationClip)
        │  [右键 → Export Animation]
        ▼
  GpuAnimationExporter 导出
        │
        ├─ 骨骼矩阵烘焙 → yihu_skinning.asset (RGBAHalf 纹理)
        ├─ 动画元数据   → yihu_data.asset (GpuAnimationData)
        ├─ 蒙皮信息编码 → 各部件 .asset (Mesh, 权重写入 UV1/UV2)
        ├─ 材质生成     → 各部件 .mat (使用 Toon/Animation Shader)
        └─ 预制体拼装   → yihu.prefab (挂载 GpuAnimation 组件)
```

---

## 二、准备工作

### 2.1 目录结构要求

项目规定了一套严格的目录约定：

```
Assets/
├── Res/Characters/<角色名>/       ← 输入目录（原始资源）
│   ├── <角色名>.prefab            ← 带 SkinnedMeshRenderer 的原始预制体
│   ├── <角色名>@idle.FBX          ← 动画文件（格式：角色名@动画名.FBX）
│   ├── <角色名>@attack.FBX
│   ├── <角色名>@move.FBX
│   └── <角色名>_weapon_0.prefab   ← 挂件预制体（不带 @ 符号，独立 MeshRenderer）
│
└── Resources/Characters/<角色名>/  ← 输出目录（GPU 动画资源）
    ├── <角色名>.prefab             ← 最终 GPU 动画 Prefab
    ├── <角色名>_body_0.prefab      ← 各部件子 Prefab
    ├── <角色名>_weapon_0.prefab    ← 挂件 Prefab
    └── Materials/
        ├── <角色名>_data.asset     ← 动画数据 (GpuAnimationData)
        ├── <角色名>_skinning.asset ← 骨骼矩阵烘焙纹理 (Texture2D)
        ├── <角色名>_body_0.asset   ← 各部件的独立 Mesh
        └── <角色名>_body_0.mat     ← 各部件的材质
```

### 2.2 资源命名规则

| 规则 | 说明 | 示例 |
|------|------|------|
| `@动画名` | 包含 `@` 的 FBX 文件被识别为动画片段 | `yihu@idle.FBX` |
| 不含 `@` 且有 MeshRenderer | 被识别为挂件（武器等独立模型） | `yihu_weapon_0.prefab` |
| 预处理体与目录同名 | 方便 `LoadPrefabOrFBX` 自动查找 | `yihu.prefab` 放在 `yihu/` 下 |

### 2.3 需要预先放置的 Shader

项目需要以下两个 Shader 放在 `Assets/Resources/Shaders/` 目录下：

- **`Toon/Animation`** — GPU 蒙皮 Shader，从纹理读取骨骼矩阵做蒙皮
- **`Toon/Default`** — 普通卡通 Shader，用于不需要蒙皮的挂件

---

## 三、导出流程总体览

导出由编辑器菜单 `Assets → Export Animation` 触发（`GpuAnimationExporter.cs:8`）。操作步骤：

1. 在 Project 窗口中选中 `Res/Characters/<角色名>` 文件夹
2. 右键 → `Export Animation`
3. 导出工具自动在 `Resources/Characters/<角色名>/` 下生成所有 GPU 动画资源

导出过程分为 **7 个阶段**，下面逐一详解。

---

## 四、导出各阶段详解

### 阶段 1：路径计算与目录创建 (第 24~30 行)

```csharp
string prefabPath = AssetDatabase.GetAssetPath(prefab);
string rawFolderPath = Path.GetDirectoryName(prefabPath);
string outFolderPath = rawFolderPath.Replace("Res", "Resources");
string materialsFolderPath = outFolderPath + "/Materials";
if (!Directory.Exists(materialsFolderPath)) {
    Directory.CreateDirectory(materialsFolderPath);
}
```

- `rawFolderPath` = `Assets/Res/Characters/yihu`
- `outFolderPath` = `Assets/Resources/Characters/yihu`
- 在输出目录下创建 `Materials/` 子目录存放材质、Mesh、纹理等

### 阶段 2：骨骼信息收集 (第 33~47 行)

```csharp
GameObject gameObject = GameObject.Instantiate<GameObject>(prefab);
Transform[] children = gameObject.transform.GetChild(0).GetComponentsInChildren<Transform>();
Dictionary<string, int> indexMap = new Dictionary<string, int>();
int boneCount = children.Length;
Matrix4x4[] bonePoses = new Matrix4x4[boneCount];  // 绑定姿态的 localToWorld 矩阵
Matrix4x4[] bindPoses = new Matrix4x4[boneCount];   // 绑定姿态的 worldToLocal 矩阵（逆矩阵）
string[] bones = new string[boneCount];

for (int i = 0; i < boneCount; i++) {
    indexMap.Add(children[i].name, i);
    bonePoses[i] = children[i].transform.localToWorldMatrix;
    bindPoses[i] = children[i].transform.worldToLocalMatrix;
    bones[i] = children[i].name;
}
```

关键数据结构：

| 变量 | 类型 | 说明 |
|------|------|------|
| `indexMap` | `Dictionary<string,int>` | 骨骼名 → 索引的映射 |
| `bonePoses` | `Matrix4x4[]` | 每根骨骼在绑定姿态下的 `localToWorld` 矩阵 |
| `bindPoses` | `Matrix4x4[]` | 每根骨骼的 `worldToLocal` 矩阵（逆矩阵），用于将世界空间矩阵转为模型空间 |
| `bones` | `string[]` | 骨骼名称数组，存入 `GpuAnimationData` |

### 阶段 3：挂件处理 (第 48~88 行)

遍历 `rawFolderPath` 下的所有文件，识别两类资源：

**3.1 动画文件**（文件名含 `@`）— 收集 `AnimationClip`

```csharp
if (rawFile.IndexOf('@') >= 0) {
    AnimationClip animationClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(rawFile);
    if (animationClip != null) animationClips.Add(animationClip);
}
```

**3.2 挂件文件**（文件名不含 `@` 且有 `MeshRenderer`）— 复制 Mesh 和材质

```csharp
// 加载挂件 prefab → 获取原始材质
// 克隆 Mesh (vertices/normals/uv/triangles)
// 创建新材质 (使用 Toon/Default Shader，开启 Instancing)
// 输出到 Resources 目录
AssetDatabase.CreateAsset(newMesh, materialsFolderPath + "/" + linkPrefab.name + ".asset");
AssetDatabase.CreateAsset(newMaterial, materialsFolderPath + "/" + linkPrefab.name + ".mat");
PrefabUtility.CreatePrefab(outFolderPath + "/" + linkPrefab.name + ".prefab", linkGameObject);
```

挂件使用 `Toon/Default` Shader 而非 `Toon/Animation`，因为它们不需要 GPU 蒙皮（固定挂载在骨骼节点上通过 `localRotation/localPosition` 跟随）。

### 阶段 4：动画帧采样与矩阵烘焙 (第 90~199 行)

这是导出流程中 **最核心** 的阶段。

**4.1 创建动画片段数据结构**

```csharp
int pixelStartIndex = boneCount * 3;  // 跳过前 boneCount*3 个像素（保留给绑定姿态矩阵）
GpuAnimationClip clip = new GpuAnimationClip();
clip.name = animationClip.name;
clip.frameRate = Mathf.RoundToInt(animationClip.frameRate);          // 帧率
clip.frameCount = Mathf.RoundToInt(animationClip.length * clip.frameRate); // 总帧数
clip.loopStartFrame = animationClip.wrapMode == WrapMode.Loop ? 0 : (clip.frameCount - 1);
clip.length = (float)clip.frameCount / clip.frameRate;
clip.pixelStartIndex = pixelStartIndex;

// 每个动画帧 * 每根骨骼 * 3像素 = 下一动画的起始偏移
pixelStartIndex += clip.frameCount * boneCount * 3;
```

**4.2 逐帧采样骨骼变换**

对每一帧：
1. 通过 `EditorCurveBinding` 获取 AnimationClip 中每条位置/旋转曲线
2. 对每条骨骼，用 `GetCurveValue()` 采样该帧的 `localPosition` 和 `localRotation`
3. 手动设置所有骨骼的 `localPosition` 和 `localRotation`
4. 计算每个骨骼的 `localToWorldMatrix`，乘以 `bindPoses`（逆矩阵）得到最终的蒙皮矩阵

```csharp
for (int b = 0; b < boneCount; b++) {
    matrix = children[b].transform.localToWorldMatrix;
    clip.bones[b].frames[f] = matrix;  // 保存完整矩阵（运行时获取骨骼世界位置用）
    matrix = matrix * bindPoses[b];     // 转为模型空间蒙皮矩阵（Shader 中蒙皮用）
    // 将 4x4 矩阵的 3 行编码为 3 个 RGBA 像素
    pixels[pixelIndex++] = new Color(matrix.m00, matrix.m01, matrix.m02, matrix.m03);
    pixels[pixelIndex++] = new Color(matrix.m10, matrix.m11, matrix.m12, matrix.m13);
    pixels[pixelIndex++] = new Color(matrix.m20, matrix.m21, matrix.m22, matrix.m23);
}
```

**矩阵编码规则**（每根骨骼占 3 个像素）：

| 像素 | R | G | B | A |
|------|---|---|---|---|
| 像素 0 | m00 | m01 | m02 | m03 |
| 像素 1 | m10 | m11 | m12 | m13 |
| 像素 2 | m20 | m21 | m22 | m23 |

第 4 行固定为 `[0, 0, 0, 1]`，不需要存储。

### 阶段 5：纹理生成 (第 112~203 行)

```csharp
int textureSize = 2;
while (textureSize * textureSize < pixelStartIndex) {
    textureSize = textureSize << 1;  // 边长取最小 2^n
}
Texture2D texture = new Texture2D(textureSize, textureSize, TextureFormat.RGBAHalf, false, true);
texture.filterMode = FilterMode.Point;  // 必须用 Point 过滤，避免矩阵值插值错误
```

关键参数：
- **纹理格式**：`RGBAHalf`（每通道 16 位浮点），保证矩阵精度
- **纹理边长**：最小 2 的幂（如 128×128），计算方式为找到 ≥ `pixelStartIndex` 的最小 2^n
- **过滤模式**：`Point`（不可用双线性过滤，否则矩阵值会被插值导致错误）
- **前 `boneCount*3` 个像素**：填充单位矩阵，留作绑定姿态

纹理最终保存为 `yihu_skinning.asset`。

### 阶段 6：SkinnedMesh 转换为静态 Mesh (第 210~288 行)

**6.1 顶点预处理**

将 SMR 的蒙皮信息编码到 UV 通道，并将顶点转换到绑定姿态：

```csharp
// 对于每个顶点
Vector4 indices = new Vector4(boneIndex0, boneIndex1, boneIndex2, boneIndex3);  // UV1
Vector4 weights = new Vector4(weight0, weight1, weight2, weight3);              // UV2

// 顶点和法线变换到绑定姿态
vertices[v] = meshMatrix * sharedMesh.vertices[v];
normals[v] = meshMatrix * sharedMesh.normals[v];

newMesh.SetUVs(1, indices);    // UV1 → 骨骼索引
newMesh.SetUVs(2, weights);    // UV2 → 蒙皮权重
```

其中 `boneIndex0~3` 从 SMR 的 `boneWeights` 获取，通过 `indexMap` 映射为全局骨骼索引。

**UV 通道编码**：

| UV 通道 | 内容 | 说明 |
|---------|------|------|
| UV0 | 原始贴图 UV | 正常纹理映射 |
| UV1 | `(index0, index1, index2, index3)` | 四个骨骼在全局数组中的索引 |
| UV2 | `(weight0, weight1, weight2, weight3)` | 四个骨骼的混合权重 |

**6.2 材质创建**

```csharp
newMaterial = new Material(Shader.Find("Toon/Animation"));
newMaterial.mainTexture = sharedMaterial.mainTexture;
newMaterial.SetTexture("_SkinningTex", texture);          // 骨骼矩阵烘焙纹理
newMaterial.SetFloat("_SkinningTexSize", textureSize);     // 纹理边长
newMaterial.enableInstancing = true;
```

**6.3 构建部件 GameObject**

对每个 SMR（身体、头部等），创建 `MeshFilter + MeshRenderer` 的新 GameObject：

```csharp
GameObject partGameObject = new GameObject(skinnedMeshRenderer.name);
MeshFilter meshFilter = partGameObject.AddComponent<MeshFilter>();
meshFilter.sharedMesh = newMesh;
MeshRenderer meshRenderer = partGameObject.AddComponent<MeshRenderer>();
meshRenderer.sharedMaterial = newMaterial;
// 复制光照参数
meshRenderer.lightProbeUsage = skinnedMeshRenderer.lightProbeUsage;
meshRenderer.reflectionProbeUsage = skinnedMeshRenderer.reflectionProbeUsage;
meshRenderer.shadowCastingMode = skinnedMeshRenderer.shadowCastingMode;
meshRenderer.receiveShadows = skinnedMeshRenderer.receiveShadows;
```

### 阶段 7：生成最终 Prefab (第 206~291 行)

创建根 GameObject，挂载 `GpuAnimation` 组件：

```csharp
GpuAnimation animation = new GameObject().AddComponent<GpuAnimation>();
animation.data = animationData;   // 关联 GpuAnimationData
animation.clipName = "idle";      // 默认播放 idle 动画
```

将所有部件 GameObject 作为子节点挂载到根节点下，然后保存为最终 Prefab。

---

## 五、运行时播放原理 (GpuAnimation)

### 5.1 组件结构

`GpuAnimation` 组件挂载在预制体根节点上（`GpuAnimation.cs`），主要成员：

| 字段 | 类型 | 说明 |
|------|------|------|
| `data` | `GpuAnimationData` | 引用导出的动画数据 |
| `clipName` | `string` | 当前播放的动画片段名 |
| `time` | `float` | 当前播放时间（秒） |

### 5.2 初始化 (Awake)

```csharp
void Awake() {
    // 构建骨骼名→索引映射
    for (int i = 0; i < boneCount; i++) {
        boneMap.Add(data.bones[i], i);
    }
    // 构建片段名→GpuAnimationClip 映射
    foreach (GpuAnimationClip clip in data.clips) {
        clipMap.Add(clip.name, clip);
    }
    // 缓存 Shader 属性 ID
    propertyStartPixelIndexID = Shader.PropertyToID("_StartPixelIndex");
    propertyBlock = new MaterialPropertyBlock();
}
```

### 5.3 每帧更新 (Update)

```csharp
void Update() {
    time += Time.deltaTime;
    GpuAnimationClip clip = GetClip(clipName);
    if (clip != null) {
        int frame = (int)(time * clip.frameRate);
        if (frame >= clip.frameCount) {
            // 循环逻辑：从 loopStartFrame 重新开始
            frame = ((frame - clip.frameCount) % (clip.frameCount - clip.loopStartFrame)) + clip.loopStartFrame;
        }
        Render(clip, frame);
    }
}
```

### 5.4 渲染更新 (Render)

```csharp
void Render(GpuAnimationClip clip, int frame) {
    int pixelStartIndex = clip.pixelStartIndex + boneCount * 3 * frame;
    
    for (int i = 0; i < childCount; i++) {
        Transform child = transform.GetChild(i);
        MeshRenderer meshRenderer = child.GetComponent<MeshRenderer>();
        
        if (meshRenderer == null) {
            // 骨骼节点 → 直接设置 localRotation/localPosition（用于挂件跟随）
            Matrix4x4 matrix = clip.bones[boneMap[boneName]].frames[frame];
            child.localRotation = Quaternion.LookRotation(forward, upwards);
            child.localPosition = matrix.GetColumn(3);
        } else {
            // MeshRenderer 节点 → 设置 _StartPixelIndex，Shader 读取矩阵做蒙皮
            propertyBlock.SetFloat(propertyStartPixelIndexID, pixelStartIndex);
            meshRenderer.SetPropertyBlock(propertyBlock);
        }
    }
}
```

**核心设计思想**：

- **有 MeshRenderer 的子节点**（身体/头部等）：通过 `MaterialPropertyBlock` 传递 `_StartPixelIndex`，Shader 从纹理中读取骨骼矩阵进行 GPU 蒙皮
- **无 MeshRenderer 的子节点**（骨骼节点）：直接设置 `localRotation` 和 `localPosition`，使挂载在该骨骼上的挂件（武器等）能正确跟随

### 5.5 公开 API

| 方法 | 说明 |
|------|------|
| `Play(string name)` | 切换到指定动画片段，重置播放时间 |
| `GetClip(string clipName)` | 根据名称获取 `GpuAnimationClip` |
| `GetMatrix(string boneName)` | 获取指定骨骼在当前帧的世界空间变换矩阵 |
| `AddWidget(Transform transform, string boneName)` | 将挂件挂载到指定骨骼节点 |

### 5.6 武器绑点：挂件跟随骨骼运动

武器、盾牌、特效挂件等需要绑定在角色骨骼上并随动画联动。GPU 动画系统通过 **骨骼节点驱动** 的方式实现这一功能。

#### 5.6.1 机制原理

GPU 动画 Prefab 的根节点下有两类子节点：

```
yihu.prefab (GpuAnimation 组件)
├── yihu_body_0    (有 MeshRenderer → 通过 Shader 做 GPU 蒙皮)
├── yihu_body_1    (有 MeshRenderer → 通过 Shader 做 GPU 蒙皮)
├── yihu_head_0    (有 MeshRenderer → 通过 Shader 做 GPU 蒙皮)
├── hand_R         (无 MeshRenderer → 纯骨骼节点，Render() 逐帧更新 Transform)
├── weapon_hand    (无 MeshRenderer → 纯骨骼节点)
└── spine          (无 MeshRenderer → 纯骨骼节点)
```

**关键区别**：骨骼节点不携带 `MeshRenderer`，它们在 `Render()` 中被直接设置 `localRotation` 和 `localPosition`（`GpuAnimation.cs:72-81`）：

```csharp
if (meshRenderer == null) {
    // 无 MeshRenderer → 这是骨骼节点
    string boneName = child.name;
    int widgetCount = child.childCount;
    if (widgetCount > 0 && boneMap.ContainsKey(boneName)) {
        // 从预制烘焙的矩阵中读取该骨骼当前帧的变换
        Matrix4x4 matrix = clip.bones[boneMap[boneName]].frames[frame];
        // 从矩阵中提取旋转（前两列分别为 forward 和 up）
        Vector3 forward = new Vector3(matrix.m02, matrix.m12, matrix.m22);
        Vector3 upwards = new Vector3(matrix.m01, matrix.m11, matrix.m21);
        child.transform.localRotation = Quaternion.LookRotation(forward, upwards);
        // 从矩阵中提取位置（第 4 列）
        child.transform.localPosition = matrix.GetColumn(3);
    }
}
```

当武器被挂载到骨骼节点下时，Unity 的 Transform 层级继承会自动让武器跟随骨骼运动——**无需每帧手动设置武器的位置**。

#### 5.6.2 骨骼节点的创建方式

导出的 GPU 动画 Prefab 中，骨骼节点 **不会自动创建**（导出工具仅生成 MeshRenderer 部件）。骨骼节点有两种创建方式：

**方式一：运行时通过 AddWidget 按需创建**

```csharp
public void AddWidget(Transform widgetTransform, string boneName) {
    if (widgetTransform != null && boneMap.ContainsKey(boneName)) {
        // 在 GpuAnimation 根节点下查找或创建骨骼节点
        Transform boneTransform = transform.Find(boneName);
        if (boneTransform == null) {
            boneTransform = new GameObject(boneName).transform;
            boneTransform.SetParent(transform, false);
        }
        // 将挂件挂载到骨骼节点下
        widgetTransform.SetParent(boneTransform, false);
    }
}
```

首次调用 `AddWidget` 时，若指定名称的骨骼节点不存在，会自动在根节点下创建一个空 GameObject 作为骨骼节点。

**方式二：预先在预制体中手动创建（推荐用于需要编辑器可视化对齐的场景）**

在导出的预制体根节点下手动创建与骨骼同名的空 GameObject，将武器作为其子节点，保存 Prefab。这样可以在编辑器中调整武器相对于骨骼的 localPosition/localRotation。

#### 5.6.3 导出阶段的挂件处理

在导出阶段（`GpuAnimationExporter.cs:48-88`），工具会自动识别 Res 目录中不含 `@` 符号且带有 `MeshRenderer` 的文件，将其作为 **独立挂件** 处理：

| 处理步骤 | 说明 |
|----------|------|
| 识别 | 文件名不含 `@` 且文件内包含 `MeshRenderer` 组件 |
| 克隆 Mesh | 复制顶点、法线、UV、三角形，保存为 `.asset` |
| 创建材质 | 使用 `Toon/Default` Shader（非 `Toon/Animation`，因为挂件不做 GPU 蒙皮） |
| 开启 Instancing | `enableInstancing = true`，挂件也能参与合批 |
| 生成 Prefab | 保存在 `Resources/` 目录下，供运行时加载 |

挂件使用 `Toon/Default` 而非 `Toon/Animation` 的原因：挂件自身不做 GPU 蒙皮，它的运动完全通过父骨骼节点的 Transform 驱动，因此使用普通的顶点 Shader 即可，效率和兼容性更好。

#### 5.6.4 运行时用法

**场景一：AddWidget 自动绑定（推荐）**

```csharp
// 加载角色
GameObject character = Instantiate(Resources.Load<GameObject>("Characters/yihu/yihu"));
GpuAnimation anim = character.GetComponent<GpuAnimation>();

// 加载武器并挂载到指定骨骼（首次调用会在角色下自动创建骨骼节点）
GameObject weapon = Instantiate(Resources.Load<GameObject>("Characters/yihu/yihu_weapon_0"));
anim.AddWidget(weapon.transform, "weapon_hand");

// 播放攻击动画 — 武器自动跟随手部骨骼
anim.Play("attack");
```

**场景二：手动挂载到预创建的骨骼节点**

如果 Prefab 中已经预先创建了骨骼节点：

```csharp
GpuAnimation anim = character.GetComponent<GpuAnimation>();

// 找到已存在的骨骼节点
Transform handBone = character.transform.Find("weapon_hand");
// 将武器挂为骨骼的子节点（在 Inspector 中预先调整好 localPosition/localRotation）
GameObject weapon = Instantiate(Resources.Load<GameObject>("Characters/yihu/yihu_weapon_0"));
weapon.transform.SetParent(handBone, false);
```

**场景三：获取骨骼世界矩阵用于特效挂点**

某些场景下不需要挂载物体，只需骨骼的世界空间位置（如受击特效、刀光轨迹）：

```csharp
// 获取手部骨骼在当前帧的世界空间矩阵
Matrix4x4 handMatrix = anim.GetMatrix("hand_R");

// 提取世界空间位置
Vector3 handWorldPos = handMatrix.GetColumn(3);

// 在该位置生成特效
Instantiate(hitEffect, handWorldPos, Quaternion.identity);
```

`GetMatrix`（`GpuAnimation.cs:33-38`）从预烘焙的 `clip.bones[b].frames[f]` 数组中读取骨骼的 `localToWorld` 矩阵（导出阶段逐帧保存的完整矩阵），再乘以角色的 `localToWorldMatrix` 得到最终的世界空间矩阵。

#### 5.6.5 完整数据流

```
导出阶段:
  Res/ 武器 prefab (MeshRenderer)
   │
   ├─ 克隆 Mesh, UV, 三角形                       → 武器.asset
   ├─ 创建 Toon/Default 材质, enableInstancing=true  → 武器.mat
   └─ 组装为独立 prefab                            → 武器.prefab (放在 Resources/)

运行时加载 & 绑定:
  1. Instantiate(武器.prefab)
  2. anim.AddWidget(武器.transform, "weapon_hand")
     └─ 在角色根下创建/查找 "weapon_hand" 骨骼空节点
     └─ weapon.transform.SetParent(骨骼节点)

运行时逐帧更新:
  3. anim.Update() → Render()
     └─ 找到无 MeshRenderer 的子节点 "weapon_hand"
     └─ 检查 widgetCount > 0（有挂件才更新）
     └─ 读取 clip.bones[boneIndex].frames[currentFrame] 矩阵
     └─ 设置骨骼节点的 localRotation 和 localPosition
     └─ Unity Transform 层级自动 → 武器跟随！
```

#### 5.6.6 注意事项

| 要点 | 说明 |
|------|------|
| **骨骼名必须一致** | `AddWidget` 的 `boneName` 参数必须与原始骨骼名称完全一致 |
| **挂件 Shader** | 武器等挂件使用 `Toon/Default`，不做 GPU 蒙皮，靠父节点 Transform 驱动 |
| **挂件材质** | 导出时挂件材质会替换为新的 `Toon/Default` 材质，保存为 `.mat` 文件到 Materials 目录 |
| **挂件不支持 Animator** | 无法通过 Unity Animator 控制挂件的独立动画；武器特效应通过代码、Shader 或粒子系统实现 |
| **更新优化** | `Render()` 中只对有子节点的骨骼节点执行更新（`widgetCount > 0` 检查），空骨骼节点跳过以节省 CPU |

---

## 七、Shader 解析 (Toon/Animation)

### 7.1 像素索引转 UV

每根骨骼在纹理中占 3 个连续的 RGBAHalf 像素。通过像素索引计算 UV 坐标：

```hlsl
inline float4 getUV(float startIndex) {
    float y = (int)(startIndex / _SkinningTexSize);
    float u = (startIndex - y * _SkinningTexSize) / _SkinningTexSize;
    float v = y / _SkinningTexSize;
    return float4(u, v, 0, 0);
}
```

例如，对于 128×128 的纹理，像素索引 384（= 128×3）对应：
- `y = 3`，`u = 0.0`，`v = 3.0/128 ≈ 0.0234`

### 7.2 从纹理重建 4×4 矩阵

```hlsl
inline float4x4 getMatrix(float startIndex) {
    float4 row0 = tex2Dlod(_SkinningTex, getUV(startIndex));      // m00~m03
    float4 row1 = tex2Dlod(_SkinningTex, getUV(startIndex + 1));  // m10~m13
    float4 row2 = tex2Dlod(_SkinningTex, getUV(startIndex + 2));  // m20~m23
    return float4x4(row0, row1, row2, float4(0, 0, 0, 1));       // 第4行固定
}
```

### 7.3 顶点着色器 — GPU 蒙皮核心

```hlsl
float startPixelIndex = UNITY_ACCESS_INSTANCED_PROP(_StartPixelIndex_arr, _StartPixelIndex);
float4 index  = input.uv1;   // 4 个骨骼索引
float4 weight = input.uv2;   // 4 个骨骼权重

// 从纹理中采样 4 个骨骼矩阵
float4x4 matrix1 = getMatrix(startPixelIndex + index.x * 3);
float4x4 matrix2 = getMatrix(startPixelIndex + index.y * 3);
float4x4 matrix3 = getMatrix(startPixelIndex + index.z * 3);
float4x4 matrix4 = getMatrix(startPixelIndex + index.w * 3);

// 混合蒙皮（顶点和法线分别计算）
float4 vertex = mul(matrix1, input.vertex) * weight.x;
vertex = vertex + mul(matrix2, input.vertex) * weight.y;
vertex = vertex + mul(matrix3, input.vertex) * weight.z;
vertex = vertex + mul(matrix4, input.vertex) * weight.w;

float4 normal = mul(matrix1, input.normal) * weight.x;
normal = normal + mul(matrix2, input.normal) * weight.y;
// ... 同理
```

**蒙皮公式**：`最终顶点 = Σ(骨骼矩阵[i] × 原始顶点 × 权重[i])`，其中 i = 0~3。

### 7.4 GPU Instancing 支持

```hlsl
UNITY_INSTANCING_BUFFER_START(Props)
    UNITY_DEFINE_INSTANCED_PROP(float, _StartPixelIndex)
UNITY_INSTANCING_BUFFER_END(Props)
```

通过 `#pragma multi_compile_instancing` 和 per-instance 的 `_StartPixelIndex`，不同角色（即使播放不同动画帧）可以在同一个 Draw Call 中合批渲染。

### 7.5 片段着色器 — 卡通光照

```hlsl
float4 frag(VertexOutput output) : COLOR {
    float4 col = tex2D(_MainTex, output.uv);
    float rgb = step(dot(output.normal, _WorldSpaceLightPos0.xyz), 0);
    col.rgb *= UNITY_LIGHTMODEL_AMBIENT.rgb * (_LightColor0.rgb - rgb) + rgb;
    return col;
}
```

使用 `step` 函数实现二值化光照（卡通效果）：dot(normal, lightDir) > 0 为亮面，≤ 0 为暗面。

---

## 八、完整操作步骤

### 步骤 1：准备原始资源

在 `Assets/Res/Characters/<你的角色名>/` 下放置：
- `<角色名>.prefab` — 带 SkinnedMeshRenderer 的角色预制体
- `<角色名>@idle.FBX`、`<角色名>@attack.FBX` 等 — 动画 Clip 文件
- `<角色名>_weapon_X.prefab` — 武器等挂件（可选）

### 步骤 2：确保 Shader 已就位

确认 `Assets/Resources/Shaders/` 下存在 `Toon_Animation.shader` 和 `Toon_Default.shader`。

### 步骤 3：执行导出

1. 在 Project 窗口中，选中 `Res/Characters/<你的角色名>` **文件夹**
2. 在 Inspector 中右键 → `Export Animation`
3. 等待导出完成（可在 Console 中查看日志）

### 步骤 4：使用生成的 Prefab

导出的 GPU 动画 Prefab 在 `Assets/Resources/Characters/<你的角色名>/<角色名>.prefab`。

**场景中使用方式**：

```csharp
// 加载
GameObject character = Instantiate(Resources.Load<GameObject>("Characters/yihu/yihu"));

// 获取 GpuAnimation 组件
GpuAnimation anim = character.GetComponent<GpuAnimation>();

// 播放动画
anim.Play("idle");
anim.Play("attack");
anim.Play("move");

// 挂载武器
GameObject weapon = Instantiate(Resources.Load<GameObject>("Characters/yihu/yihu_weapon_0"));
anim.AddWidget(weapon.transform, "weapon_hand");

// 获取骨骼世界矩阵（例如用于特效挂点）
Matrix4x4 handMatrix = anim.GetMatrix("hand_R");
```

### 步骤 5：批量渲染（GPU Instancing）

由于所有部件材质都开启了 `enableInstancing = true`，且 Shader 支持 `multi_compile_instancing`，Unity 会自动将使用相同材质的不同角色合批。**不需要额外代码**。

---

## 九、关键注意事项

| 注意事项 | 说明 |
|----------|------|
| **纹理过滤模式** | 必须为 `FilterMode.Point`，不能使用双线性过滤，否则矩阵值会被错误插值 |
| **纹理格式** | 必须为 `RGBAHalf`（16 位浮点），`RGBA32`（8 位）精度不足以存储矩阵数据 |
| **目录命名** | 输入必须在 `Res/` 下，输出自动写在 `Resources/` 下，大小写敏感 |
| **动画文件命名** | 必须包含 `@` 符号才能被识别为动画文件 |
| **骨骼数量上限** | 受纹理尺寸限制：128×128 纹理可存储 2730 个骨骼×3 像素的信息；若动画帧数极多，需增大纹理 |
| **顶点 UV 通道** | SMR 的 `boneWeights` 信息写入 UV1 和 UV2，若原始 Mesh 使用这些通道则会有冲突 |
| **材质数量** | 相同材质会被复用（通过 `materialMap` 字典去重），不同 SMR 若使用同一材质只会创建一份 |

---

## 十、总结

GPU 动画 Prefab 的制作流程可概括为：

1. **骨骼矩阵烘焙** — 将 AnimationClip 逐帧采样，编码为 RGBAHalf 纹理
2. **蒙皮信息编码** — 将骨骼索引和权重写入 Mesh 的 UV1/UV2
3. **SMR → MFR 转换** — 用 `MeshFilter + MeshRenderer` 替换 `SkinnedMeshRenderer`
4. **运行时纹理采样** — Shader 从纹理读取矩阵，在 GPU 端完成蒙皮
5. **GPU Instancing 合批** — 同材质角色合并到一个 Draw Call

这套方案将角色动画的 CPU 开销降至极低，非常适合 **MMO、RTS、无双类** 等同屏大量角色的游戏场景。
