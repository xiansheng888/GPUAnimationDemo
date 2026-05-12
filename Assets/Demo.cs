using System.Collections;
using System.Collections.Generic;
using UnityEngine;

public class Demo : MonoBehaviour
{
    // Start is called before the first frame update
    public Transform weapon;
    public GpuAnimation gpuani;
    void Start()
    {
        gpuani.AddWidget(weapon.transform, "rweapon");

    }

    // Update is called once per frame
    void Update()
    {
       // weapon.transform.position = gpuani.GetMatrix("rweapon").GetColumn(3);
         
        
    }
}
